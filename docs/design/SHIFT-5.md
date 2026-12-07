# Shift 5: the self-hosted compiler's memory and speed against NativeAOT

Design lead: `design-lead-5`. Branch `work/shift-5`. Thread `shift-5`. Test range 700–749 (all prefixes).
Status: **APPROVED** (lead, coord/shift-5/20261205-212831-lead.md); stubs on `work/shift-5` at 0030977. This file is the single source of truth for the shift; the
implementers' questions are answered here.

## 1. The problem, measured

Container: 4 cores, 15 GB, Linux, .NET SDK 11.0.100, Node 24.23, Emscripten 3.1.56. Every number below came from that
container on 2026-12-05. The commands are in section 1.4.

### 1.0 Targets (the shift's acceptance, from the lead's approval)

- **SPEC proof 3:** the self-hosted compiler beats NativeAOT-LLVM's WebAssembly build of il2wasm on compile time and peak
  memory for the same inputs, in the same Node. Today's NativeAOT-LLVM column (loaded machine, rerun unloaded): hello
  7.72 s / 248 MB RSS, mix 23.40 s / 371 MB RSS. The self-hosted column is reported against it at every merge.
- **The split check passes on the self-compile** (`IL2WASM_GROUPS_SPLIT=1`: the type-system side and the work side in
  different components), reported **with and without** piece 0's DebugInfo.cs change, so the result is owed to the
  general rules and not to editing the program being measured.
- **f69's program compiles inside 4 GiB** with the self-hosted compiler.

### 1.1 The three builds of il2wasm

| Build | How | Size | Built in |
|---|---|---|---|
| .NET (JIT) | `dotnet build -c Release` | – | – |
| NativeAOT-LLVM wasm | `dotnet publish tools/selfhost-naot/il2wasm-naot.csproj -c Release` (net10.0, browser-wasm, ILCompiler.LLVM 10.0.0-rc.1) | 46 MB wasm + 132 KB JS | 96 s |
| self-hosted | il2wasm compiles itself (docs/SELFHOST-IL.md), `--max-pages 65536`, `DOTNET_GCHeapHardLimit` 12.5 GiB | 20.9 MB | 909-931 s, 8 rounds, peak RSS 8.65-8.74 GB (4 cores, 15 GB; section 8) |

NativeAOT-LLVM's build gives the .NET build's module byte for byte on both samples (`all the same`). The rows below use
builds from one source: work/shift-5 c0bcfd5, plus shift 2's Ownership.cs fix ed51edc9 for the self-hosted module and
its .NET reference (`DIFFERS` in the tool's output for that run came from comparing against a .NET build without the
fix; against the same-source .NET build both modules are byte-identical).

### 1.2 Compile time and peak memory, same inputs, same Node (SPEC proof 3)

`node tools/selfhost-naot.mjs --self il2wasm.self.wasm tools/selfhost-il/Samples/hello.cs tools/selfhost-il/Samples/mix.cs`
(20261205, machine quiet, load about 2):

| Program | Build | Time | Peak RSS | Linear memory | Same module |
|---|---|---|---|---|---|
| hello.cs | NativeAOT-LLVM wasm | 7.59 s | 245 MB | 111 MB | yes |
| hello.cs | self-hosted | 190.93 s (25.2x) | 924 MB (3.77x) | 328 MB (2.95x) | yes (same source) |
| hello.cs | .NET JIT (reference) | 11.30 s | 273 MB | – | – |
| mix.cs | NativeAOT-LLVM wasm | 24.41 s | 367 MB | 231 MB | yes |
| mix.cs | self-hosted | 546.91 s (22.4x) | 1,445 MB (3.94x) | 947 MB (4.11x) | yes (same source) |
| mix.cs | .NET JIT (reference) | 21.73 s | 488 MB | – | – |

Before shift 2's fix, the self-hosted module failed on both programs (ArgumentNullException in Groups.cs BuildGraph):
a miscompile on main of byref-like local keeps after IR inlining (repro f586 in shift 2's range, fixed in Ir/Ownership.cs).
The self-hosted compiler is 22-25 times slower than NativeAOT-LLVM's build and holds 3-4 times its memory. That gap is
proof 3's open item; the memory part is what this shift's split addresses, the time part needs its own profile (1.2a, by phase, below).

### 1.2a Where the self-hosted compiler's time goes (hello.cs, IL2WASM_IL_PHASES=1)

Self-hosted against the .NET build of the same source, both with one processor. NativeAOT-LLVM's build takes about 0.65
times .NET's time in total; its JavaScript glue does not pass the environment through, so it has no phase log.

| Phase (all rounds) | self-hosted | share | .NET | ratio |
|---|---|---|---|---|
| lower | 101.5 s | 54.6% | 5.7 s | 17.8x |
| reach | 42.0 s | 22.6% | 2.6 s | 16.1x |
| encode | 12.9 s | 6.9% | 1.4 s | 9.3x |
| signatures | 9.7 s | 5.2% | 0.9 s | 11.4x |
| released | 8.7 s | 4.7% | 0.4 s | 21.4x |
| type sets | 6.2 s | 3.3% | 0.5 s | 12.6x |
| groups | 3.9 s | 2.1% | 0.3 s | 12.6x |
| total | 186.0 s | | 11.9 s | 15.6x |

Every phase is 9-21 times slower: no single algorithm causes the gap; it is the per-operation cost of il2wasm's own output
(counts, arena links, dispatch, checks). "released" (freeing a round) is the worst ratio, which is what the split reduces;
the rest belongs to the shifts that own code quality (shift 2's counts share, shift 1's compile time). Function-level profile (a self-hosted module built with IL2WASM_NAMES=1, hello.cs under `node --cpu-prof`, 190.9 s):

| Where | Share |
|---|---|
| the memory run time, all of it (rt.*, Il2Wasm.Runtime.Rt.*) | 83.2% |
| of which the arena (rt.arena_visit 15.6%, rt.arena_is_slot 15.5%, arena_clear 2.7%, arena_free 2.6%, ArenaRetain/Release/Visit/Link...) | 46.3% |
| of which counts (load_retain 9.5%, release 6.8%, retain 4.3%, store_ref, destroy) | 23.4% |
| of which locks, regions and stripes (one processor) | 6.4% |
| interface and virtual dispatch stubs (GetHashCode, Equals, MoveNext, Dispose) | 9.6% |
| the compiler's own code | the rest, under 8% |

So the time gap is the memory model's cost. Nearly half is the arena: the type system and the work side share one cycle
group, so almost every work object is an arena member, every store into it asks arena_is_slot, and every release walks
it (arena_visit). The split moves the work side out of the arena, so it is the main lever on time as well as on memory.
The counts' 23% is shift 2's share, and the locks' 6.4% in a one-processor run is shift 3's.

### 1.3 Why the self-hosted compiler keeps every round: the groups of the self-compile

From the self-compile's own groups trace (`IL2WASM_GROUPS_TRACE=1 IL2WASM_GROUPS_MINCUT=1`, round 0):

- The graph: 10,660 types, 20,605 hubs, 98,031 edges. **One cycle-capable component holding all 10,660 types**, and
  all 10,660 are on one strongly connected component of the graph itself, before capability is asked. So the
  problem is first the **edges** (what the type graph says a slot can hold), and only second the closing proofs.
- Closing hubs by why: **reflection can set fields (FieldInfo.SetValue reached) 15,360**, unproven store 301, store
  through an address 175, struct through an address 141, dependent handle 17. One reachable `FieldInfo.SetValue`
  (System.Text.Json's reflection serializer, reached from DebugInfo.cs) closes every field hub of the program, turns
  off constructor contexts (`TypeSets.InitPatternField`: `_ctorReflSets`) and Persistent statics (Solver.cs).
- Store sites: 38,817; fallback (Link, LinkAt, Move) 49.0%.
- Minimum cut type system → round: **4 edges**: into `IlContext` (16+ round-side fields hold it, and it reaches the
  round), into `MetadataReader`, out of `EcmaModule._peReader` (closing only because of reflection), and the dependent
  handles' values of `ConditionalWeakTable<object,object>.Container` (a set of 10,656 types: every type).
- The last hub with no hub at all: `EcmaField > (set) > Ir.Body`: an object-typed set that holds every type.

At run time this is what keeps the rounds: a round object that stores a reference to a type-system object
(`Body.Method = m`, `IlCompiler._ctx = ctx`) is a `Link` store, which merges the two run-time arenas
(`Rt.ArenaLink`, union-find). Arenas never split (no partial drop), and the type system is held to the end, so every
round's objects are merged into one arena that is freed at exit. f69 (System.Xml.Linq reached) runs out of 4 GiB
for that reason, while the .NET build's live heap falls at each round.

### 1.3a The same with DebugInfo.cs's change (piece 0, the program edit; measured after approval)

The input il2wasm built with DebugInfo.cs writing its JSON strings through `JsonEncodedText` (commit baba772), the same
compiler: `reflection sets fields: False`; 93,603 bodies (99,277 before); graph 9,731 types; **58 cycle-capable
components, the largest 6,620 types** (one of 10,660 before); closing hubs: unproven store 2,313, struct through an
address 648, store through an address 238, dependent handle 14; fallback stores 32.4% (49.0% before); Persistent stores
213 (0 before). The split check still fails: the 6,620-type component holds 18 type-system types and 228 work-side
types. So the reflection serializer alone made every hub closing, and its removal (or piece 1's scope, which must reach
the same result without the edit) is the first step; the edges (pieces 2 and 3) are still needed for the split.

### 1.4 How the numbers were obtained

```bash
dotnet build il2wasm.sln -c Release && node tools/build-corelib.mjs
DOTNET_GCHeapHardLimit=0x2C0000000 IL2WASM_MEM_TRACE=1 IL2WASM_GROUPS_TRACE=1 IL2WASM_GROUPS_MINCUT=1 IL2WASM_GROUPS_LASTHOPS=1 \
  dotnet src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll \
  -o il2wasm.self.wasm --max-pages 65536 --framework artifacts/framework
dotnet publish tools/selfhost-naot/il2wasm-naot.csproj -c Release -o tests/out/selfhost-naot/naot   # EMSDK set
node tools/selfhost-naot.mjs --self il2wasm.self.wasm tools/selfhost-il/Samples/hello.cs tools/selfhost-il/Samples/mix.cs
```

`tools/bench-naot-wasm/peak.cjs` now also writes the linear memory to `PEAK_FILE` each time it grows: NativeAOT-LLVM's
build of il2wasm ends its process without Node's `exit` event (neither `exit` nor `process.reallyExit` is seen), so the
old exit hook printed nothing. Stdout is unchanged for bench.mjs and the frame tools.

## 2. The design

The memory rules stand: no GC, no deferred frees, no run-time cycle walk beyond the drop check and the 8-step owner
chain search, no partial drop. "Free each round at its end" is therefore not a run-time mechanism: a round can only
be freed at its end if its objects were **never merged** with the type system's at run time, and that is decided
statically, by the type graph. So the two options of the task are one design: **split the group statically, and the
round is freed at its end as a group of its own**, when the round holder lets go of its compiler (IlCompiler's
`RoundHolder`, already written so that one round is held at a time).

The split condition, checked by a new switch (section 3.4): **no type of the round side is reachable from a type of
the type-system side in the groups graph.** Then every round → type-system edge leaves the round's component: its
hubs are `Outside`, its stores `Plain` (a counted reference, no arena merge), and the round's own cycles are a
component of their own whose last outside reference is the holder's.

What blocks it is imprecision of the edges, in four classes, each a pattern any program has (a long-lived context with
per-iteration work: a compiler, a server with requests, a game with levels). Each gets a general rule ("typed edges":
an edge carries the types that really flow there, not the declared cone):

### 2.1 Typed edges 1: reflection writes reach only reflectable fields

Today one reachable `FieldInfo.SetValue` closes every field hub, disables constructor contexts and Persistent statics.
A `FieldInfo` exists at run time only for a field the module's member records list (`Lower/MemberRecords.cs`: the
fields the reflection queries the type flow resolves can reach, `Reach/TypeFlow.cs`; a query it cannot follow keeps the
members of the user types the program constructs). The groups run before lowering, so piece 1 computes that set from
the same resolved queries the records are built from, before the solve's groups, and the records then assert they list
no field outside it (a checked-build trap). So:

- `ReflectionSettable(FieldDesc f)`: f is in the kept reflection field table **and** SetValue (or
  `SetValueDirect`, `FieldInfo.SetValue` overrides, `TypedReference.SetTypedReference`) is reached. Every other field
  is out of reflection's reach.
- The type sets model the write: the value argument's set of every reached SetValue call flows into the key of every
  settable field whose declared type admits it (today it is not modelled at all: the closing was the only defence).
- Groups closes only settable fields' hubs; constructor contexts and Persistent are refused only for them.

Sound because a field with no `FieldInfo` cannot be named by reflection (no `RuntimeFieldHandle` for it is in the
module). `IL2WASM_NO_REFLECT_SCOPE=1` gives today's rule.

### 2.2 Typed edges 2 (re-scoped after measurement): delegate targets by creation, and the roots of the object slots

**Measured after approval, and it replaced the first version of this section** (a wide set of cones past the 64-type
cap). Self-compile, round 0, input with DebugInfo's change, a local hook D (all commands in 1.4, `IL2WASM_GROUPS_CUT` is
the existing measurement-only switch that drops a hub's edges):

| Experiment | Largest component | Split check | Fallback stores |
|---|---|---|---|
| as is | 6,620 | FAIL (18 type-system / 228 work types share it) | 32.4% |
| `IL2WASM_TYPESETS_CAP=100000` (any widening's upper bound) | 6,618 | FAIL | 32.4% |
| cut every delegate target hub | 6,620 | FAIL, 12 last hops left | – |
| cut the delegate target hubs and those 12 object slots | 2,096 | **ok** (type system in components of 8 and 2 types) | 18.5% |

`IL2WASM_GROUPS_LASTHOPS`: of 212 distinct last hubs from the type system to the work side, **182 are per-delegate-type
target hubs** (`delegate target of Func<TypeDesc,MethodDesc,MethodDesc>`, `Action<MethodDesc>`, …): every delegate of a
type shares one target hub, so `IlContext.PreinitState` → `PreinitManager._impl` (a `Func`3`) reaches the targets of
every delegate of that type, among them closures that hold `IlCompiler`. The other 12 are object-typed library slots
whose sets are Top: `Task.m_stateObject`, `Task<object>.m_result`, `Delegate._target` (via `WithList`), async
state-machine boxes' `StateMachine`, `object[]` elements, `ExceptionDispatchInfo._exception`, `Dictionary` entries with
object keys or values, `KeyValuePair<string,object>[]`, two HTTP/diagnostics fields. `IL2WASM_TYPESETS_TOPROOTS` names the
roots behind such Top sets: reflection invoke results (`Meta.ArgsFrom`'s `Rt.Borrow<object>`, 8,742 variables;
`RuntimeFieldInfo.GetValueInternal` → `TypeInfo.Invoke`, 5,886), span element addresses the solve does not place
(`ReadOnlySpan<T>.get_Item`'s returned address, about 7,000 over its instantiations), external parameters
(`StableKey.Of(object)`, 601), stores through addresses. The cap itself is a root of 36 variables. So:

**2.2a Delegate targets by creation.** A delegate value's memory type set carries, beside its delegate type D, the
type of its target: a delegate made by `ldftn/newobj D(target, fn)` with target set T has the pseudo-types `(D, t)` for t
in T (a static method's delegate: `(D, none)`). `Delegate.Combine`/`Remove`/`WithList` lists hold the union of their
operands' pseudo-types (invocation lists are per-D arrays already, Groups.cs's delegate model). The groups graph makes one
node per `(D, t)`, a member of D's type for everything but its target hub, whose edges go to t only. Sound because a
delegate's `_target` is written only at its creation (and by `WithList` copying another delegate's target, which keeps
the pseudo-type of that delegate). Today's per-type hub is the case of one pseudo-type per D.

**2.2b Roots of the object slots.** Each Top root above gets a rule, in this order, until the 12 slots are not Top: span
element addresses (`ReadOnlySpan<T>/Span<T>.get_Item`, `GetPinnableReference`, the indexer over an array or an inline
array: the address names the elements of the span's source, which the type sets already give `Span._reference`
through ref-field address sets); reflection invoke results typed by the member records (the union of the declared return
types of the methods whose thunks the records hold, and of the field types for GetValue); external parameters that are
only external because a delegate or interface call reaches them (`StableKey.Of`, `Worklist.Signal`). Each rule has a
switch and is measured by the split check and the TOPROOTS count.

### 2.3 Typed edges 3: holder-typed keys for every store, not only constructor-only fields

Constructor contexts (TypeSets `CtorInits`, `HolderKey(f, holderType)`) already give a field that **only constructors
store** one key per exact holder type, written at the call (`newobj C(args)` or `base..ctor(this, args)`) with the
call's own argument sets. Round 5 found the remaining base-constructor imprecision (`Exception._innerException` holds
`IlCompiler+GenerationsSeen` for every exception type; sixteen MethodDesc-typed fields) is the same pattern where the
field also has other stores. Generalise:

- **Every** store `x.f = v` into a reference field of a class with more than one constructed subtype in its cone
  writes `HolderKey(f, h)` for each exact type h in x's set (the wild key when x's set is Top or wide); a read `x.f`
  reads the join of `HolderKey(f, h)` over x's set (and the wild key). A field of a class with one constructed type
  keeps its one key (no cost).
- **Parameter store summaries**: a method (constructor or not: setters, `Init` methods) whose body stores its own
  parameter p into `this.f` by one store has that store applied at each direct call with the call's receiver set and
  argument set, and not in its body. A virtual call applies it per dispatched target. The method's summary records the
  pairs `(f, p)`; `CtorInits` becomes this summary.
- The groups graph builds one hub per `(f, h)` key (today: only for init-pattern fields), so the edge from h through f
  goes only to what was stored into f of an h.

### 2.4 Typed edges 4: canonical code and the remaining object slots

`ConditionalWeakTable<K,V>.Container` is analysed in its canonical form (`Container<__Canon,__Canon>`, printed
`<object,object>`), so the dependent handles of every CWT in the program end in one set, though Groups.cs already makes
one dependent hub per CWT instantiation. With holder keys (2.3) a store in canonical code whose receiver's exact type is
known writes the instantiated holder's key, which is what that hub reads; the dependent-handle store itself
(`DependentHandle.Target`/`Dependent`) is a slot of the container, so it gets the same treatment. Whatever object slots
remain after 2.1–2.4 are named by the split check (3.4) with their TOPROOTS cause, and each becomes either a rule of
this shift or a real edge (2.5).

### 2.5 What remains real, and the program

After 2.1–2.4 a remaining path from the type system to the compile's working objects is a real edge of il2wasm's own
code, which .NET keeps too. Known candidates:

- `IlContext.PreinitState` (typed `object`) holds the `PreinitManager` round 0's `IlCompiler.PreMgr` makes. It holds
  only compilation-scoped data, so with typed edges it should not reach the round. If the split check still finds it,
  the field gets its own type; `Types/IlContext.cs` is shift 4's (piece B), so that is asked in `shift-4`.
- DebugInfo.cs serializes plain strings with `JsonSerializer` (reflection-based), which is what reaches
  `FieldInfo.SetValue` in the self-compile (to be confirmed by piece 1's report). `JsonEncodedText.Encode` gives the
  same escaping without the serializer; that removes reflection from il2wasm's own compile (and the NativeAOT-LLVM
  build's trimming warnings) and changes no output. It is a change to the program, made by the design lead (piece 0),
  and the general rule of 2.1 still serves every other program.

### 2.6 Rounds go away (shift 6); the problem does not

Shift 6 replaces the rounds with one fixed point (lead DECISION 20261205-212030). The memory problem is not about rounds:
it is that **every object the compile makes and later lets go** (bodies, IR nodes, per-function lowering state, the
solve's working sets) is merged at run time with the type system's arena the first time it stores a reference to a type
or method, and so lives to the end. With rounds, that shows as "every round kept"; with one fixed point, as "every
function's IR kept until exit". The split condition is therefore stated between the **type system** (`EcmaModule`,
`EcmaType`, `MethodDesc`, `FieldDesc`, `IlContext`, `MetadataReader`, `PEReader` and what they hold) and the **work
side** (`Ir.Body`, `Ir.Node`, `IlCompiler`, `FunctionLowering`, `Analyzer`, `ProgramSolution`), not about rounds, and it
holds whichever loop drives the compile.

### 2.7 What this does not do

- No immortal roots for `IlContext`: strict liveness stands (the owner's ruling), and the split makes them unneeded.
- No run-time change: `Runtime.cs`'s arena code is untouched; fewer stores reach it.
- No ownership inference: shift 2 decides counts and owned stores (`StoreReason.Owned`). This shift changes the memory
  **type sets** (`Memory/TypeSets.cs`: what a slot can hold), which shift 2's groups piece reads. Shift 2's `Owned`
  takes trees out of the arena store by store; the split takes a whole side out by the graph. They compose: either
  proof makes a store not a `Link`.

### 2.8 Delegates on both sides: a component tag per delegate object (proposed 20261206; measured no-go, not built)

**Measured no-go (20261206, impl-5-tags, coord/shift-5/20261206-062308; lead's DECISION 062342).** The gate below asked
whether the self-compile's A->B witness after hook E's per-D union is a split delegate. It is not. Self-compile of the
CLI's il2wasm.dll (work/shift-5 ea5a05e + work/shift-2-hooke-union 9d4cfde, round 1, 17,356 constructed types,
IL2WASM_GROUPS_SPLIT=1):

| run | GroupSplit | capable components | graph |
|---|---|---|---|
| pseudo on, per-D union (as designed) | FAIL: side A (17 types), B (285) in #1 | 1, 17,356 types | 64,026 nodes, 168,604 edges |
| pseudo on, no union (`IL2WASM_GROUPS_NO_DELEGATE_UNION=1`, local switch) | FAIL, same sides | 1 | 64,026 / 168,604 |
| pseudo off | FAIL, same sides | 1 | 63,448 / 165,733 |
| pseudo on, IL2WASM_LOCAL_KEYS=1 | FAIL, same sides | 1 | 64,026 / 168,604 |

The graph is one component before any union, so the union merges nothing and a tag per delegate object (which only
replaces that union) cannot split it. The witness is the same in all four: IlContext -PreinitState-> PreinitManager
-_impl-> Func`3<TypeDesc,MethodDesc,MethodDesc> -Delegate::_target: Top-> Ir.Body -Method-> EcmaMethod, where the Top
is the type sets' rule `[init] Key Field F Delegate::_target` (every delegate's target Top), which GroupSplit reads, so
it says nothing about pseudo nodes. Do not build this section. Next (B3's remainder): the first non-delegate edge that
closes A to B (GroupSplit with the _target rule replaced by hook E's pseudo targets, then the closing hubs by why:
unproven store 6,472, struct through an address 1,675, store through an address 450); then whether the _target rule can
retire now that hook E's pseudo nodes exist.

The proposal as written, kept for the record:


**Why.** Hook E gives each delegate creation site its pseudo nodes (D, t). But the run time reads an object's component
from its type id (`Rt.SccOf(typeId)`, a table), and every D carries D's id. So a sound Groups has to union every capable
component that holds a node of D (section 8, hook E). When one delegate type sits on a cycle on both sides, that union
puts the sides back together. c707 shows it, and so does the self-compile's only known A->B witness:
`Func<TypeDesc,MethodDesc,MethodDesc>` closes `IlContext -> PreinitManager -> Func@closure -> closure -> IlContext` and
also cycles over per-round objects. Pseudo ids remove the edge statically. The run time still can't tell the two
Func groups apart.

**The rule.** A delegate object carries the number of its own component. It is written once, when the delegate is
made, and read only by the arena runtime. Type ids, GetType, casts, dispatch, equality and reflection don't change.
- The tag is a new `int _scc` field in Delegate (Delegate.Mono.cs). A delegate is a header (8 bytes) plus _target,
  _fn and _list (12 bytes), allocated at 24 at least (`WithList`: `size < 24 ? 24 : size`). So the field takes 4
  bytes that are padding today. No delegate grows.
- Where D is cycle-capable in more than one component, Groups gives D a split entry in the run-time table:
  `SccOf(D) = SplitBit | c0`, where c0 is the component of D's own node (a D whose target is unknown).
- `Rt.SccOfObj(o)` is `g = SccOf(typeId(o)); if ((g & SplitBit) != 0) g = o._scc != 0 ? o._scc : g & ~SplitBit`.
  It takes the place of every SccOf of an object's type id in Boundary/Runtime.cs (nine sites today: JoinOwned, the
  visit and is_slot walks, ArenaOf's members, Dropped). A type that isn't split pays one AND and a branch, with the
  same table load as today.
- Creation sites: lowering a `newobj D(target, fn)` whose Groups facts give the site a tag stores that constant into
  `_scc` after the constructor (`IGroupFacts.DelegateTag(site)`, 0 = none). Sites of unsplit types store nothing, so a
  program with no split D stays byte for byte as today. Delegates the runtime makes without a site (CreateDelegate,
  GetDelegateForFunctionPointer) keep 0, which reads as c0.
- Copies: `WithList` (Combine and Remove) copies `this._scc` into the new delegate. MemberwiseClone copies the field.

**The static side (Groups, hook E's replacement for the per-D union).** Components are computed over the pseudo
nodes as today. Then, for each split D:
1. Each creation site gets the component of its pseudo nodes. A site whose nodes fall in several components unions
   just those components.
2. Each site that copies a delegate unions the components of every pseudo node in its input sets: the runtime's
   WithList (through Delegate.Combine and Remove callers) and MemberwiseClone of a delegate. A copy carries its
   source's tag, so any tag a copy can carry names one merged component.
3. D's own node (unknown targets) is c0, and every site with an unknown target set is tagged c0.

D's arena tables (ArenaSlots, visit, is_slot) are the union over its components. That is sound because each run-time
walk already skips a child whose component differs from the group's (`SccOf(child) != g`, now SccOfObj).

**Soundness.** Each delegate object's tag is the component of every pseudo node it can be, so the run-time check
`SccOfObj(val) == SccOfObj(container)` holds exactly when Groups' graph puts the two in one component. That is the
same invariant the type-id table gives every other type. No run-time cycle walk is added, and nothing is freed
partially or later. A cross-component store remains a counted outside reference, as for any two types in different
components.

**What it costs.** No memory, since the field is in existing padding. Code: one constant store at each creation site
of a split D, and the SccOfObj branch in the arena runtime. When nothing is split, modules are byte-identical, and
`IL2WASM_NO_DELEGATE_TAGS=1` forces the per-D union.

**Files and owners.**
- Memory/Groups.cs, steps 1-3 and DelegateTag: shift 2 (design-lead-2). It replaces the per-D union, which stays
  under the switch.
- Delegate.Mono.cs (`_scc`, WithList) and Boundary/Runtime.cs (SccOfObj and its sites): CoreLib runtime, asked
  of their owners.
- The newobj lowering: the lowering file's owner (shift 6's IlCompiler.cs: a partial-method hook, as SetFamilyHook).
- Tests: c708 (c707's pattern, where the split holds and nothing leaks under IL2WASM_DELEGATE_PSEUDO=1); c709 (Combine
  across the sides joins exactly the components rule 2 names, live 0); c718 (CreateDelegate of a split D gets tag 0
  and c0).

**Order.** This comes after hook E's per-D union is fixed (impl-5-wide, lead 02:46), because that union is what this
replaces. If the self-compile's next A->B witness after hook E is not a split delegate, this section waits.

### 2.9 What joins the sides after hook E: four classes, four pieces (20261206, lead's DECISION coord/shift-5 065840)

Measured by impl-5-tags on the self-compile (work/shift-5 ea5a05e + work/shift-2-hooke-union 9d4cfde, round 1, about
17,500 types; coord/shift-5 063705 and 065812). In the type sets, side A (17 types) reaches side B (285) only through
Top keys: with every Top edge skipped there is no A->B chain, and B->A stays exact. The groups graph adds its own
cones, so emptying the 13 frontier keys alone does not split it; peeling the groups' own A->B paths (IL2WASM_GROUPS_CUT,
12 rounds) shows four classes:

- **C1, a real cycle in our compiler.** Lower/Preinit/Emit.cs:27 stores in `ctx.PreinitState` a PreinitManager whose
  delegate `(x, s) => ImplementationOn(ctx, x, s)` captures the IlCompiler (ImplementationOn is an instance method):
  IlContext -> PreinitManager -> closure -> IlCompiler -> IlContext. No analysis may split it; the program holds it.
  Fix: our own code changes (lead: allowed; the rules forbid special-casing libraries, not designing our compiler for
  ownership). PreinitManager gets what it needs without capturing the IlCompiler (a static ImplementationOn over
  context-held state), or the manager lives on the IlCompiler. Behaviour and module bytes unchanged.
- **C2, ConditionalWeakTable values.** One closing hub, "dependent handles' values" of CWT<object,object>, whose values
  are object's cone. Fix: per CWT instantiation and key type, the values' set from its insertion sites (Add,
  AddOrUpdate, TryAdd, GetValue's factory), at the existing per-owner hub (Groups.cs ~2012); the cone stays when any
  insertion site is not seen.
- **C3, object-typed library slots that are Top** (Task.m_stateObject, m_continuationObject, Task<object>.m_result,
  object[] elements, async state-machine fields, header slots' owned arrays): the tail; each peel round finds another.
  A Top slot reads as its declared type's cone (TargetsNode -> ConeNode(declared)), and object's cone admits side B.
  Fix to measure first: for a Top slot, the cone of the types actually stored into that field anywhere (a
  field-insensitive stored-types set from the store sites). Sound only when every store into the field is seen: any
  address store, unproven store, reflection write (ReflectWrites' scope), Unsafe/RawStores, or external caller keeps the
  declared cone. If it closes the tail it is the piece; otherwise the exact sets (local keys' line) are.
  **C3 is also a determinism defect (lead's DECISION coord/integration 085633).** Under threads, a merge into a group
  that holds library statics happens at a moment that depends on timing. That group is never partly dropped, so the
  same program keeps a different set of objects to its exit from run to run.
  - **Repro:** t622 on b2 (work/integrate-runtime f593422a); design-lead-3's report is coord/integration 085600.
  - **What survives:** DisplayClass0_0 1, Person 4, and 1, 2 or 3 of the three per-thread DisplayClass0_1 closures.
    - Each survivor's count word is -2 (a group member). They share an arena with EnumerableQuery`1, the
      ConstantExpression(closure) nodes, FieldExpression and ListArgumentProvider.
    - That arena is joined, through members at count -3, to TypeExtensions.s_paramInfoCache, InstructionList.s_loadFields,
      Expression.s_lambdaDelegateCache, EnumerableRewriter's MethodInfo lookup, RuntimeMethodInfo and RuntimeFieldInfo.
  - **Not a count race:** the four count switches change nothing, and checked runs are clean.
  - **Bisect, four variants of t622:**
    1. `me` not used in the expression trees: only Person 4 survive.
    2. Plain Enumerable instead of IQueryable: no closures, no people (only Program+<>c).
    3. Thread array cleared after Join: no change.
    4. Thread.Sleep(300) after the final query: no change.
    So the expression trees' ConstantExpression(closure) is what joins the closures to the static caches' group.
  - **Done-condition for this class:** t680, in ThreadPrograms, because the merge's timing needs threads. It is written
    by whoever fixes C3, as that fix's first commit, from t622's old closure line (lead 103014; impl-3-counts renamed).
    It expects 0 closures, the same count every run. t622 meanwhile counts only DisplayClass0_0 and Person
    (`// live-uncounted:`, work/shift-3 e57b58e9).
- **C4, Delegate::_target / _list,** Top by the type sets' rule. After C1-C3: measure TargetsNode reading hook E's
  pseudo nodes for _target instead of the rule.

Pieces, in order (each verified by the suites; on the self-compile once main's out-of-memory is fixed):

| piece | class | files (owner) | tests | who |
|---|---|---|---|---|
| B5 `impl-5-tags` | C3. Stored types measured and dropped (coord/shift-5 070527: of 600 cone hubs, 377 receive a Top value and 213 are written through addresses or reflection; 10 retargeted; still one component). Now: the type sets' largest Top roots, one pretend-exact switch each (Array.InternalCreate VarLd 11,989 vars; Func<..., IEnumerable<...>>.Invoke returns "not covered"; the PropRecord element key), ranked by unknown variables (45,670 of 365,143), the A->B frontier and the split; fixes designed only for roots that move the frontier, each general (lead 070548) | read-only, then TypeSets.cs (queue) | c820-c829 | impl-5-tags |
| B5a | StaticLoads.cs builds its hoisted Instrs from b[i].Ref instead of a Dictionary<object,int> key read back through Deconstruct's out: 1 component of 17,568 types -> 27, largest 13,077 (coord/shift-5 074356). Lands as a program edit like piece 0 (design-lead-5's final ruling, 0747; lead 074600): proof 3's table and every split report give the numbers with and without it; modules byte-identical; suites green | Wasm/StaticLoads.cs | none new | impl-5-tags |
| B5b | the general fix: the type sets carry a dictionary key's set through KeyValuePair<,>.Deconstruct's out and the enumerator's Current.Key, so such an out gets what was put in as keys, not Top. Done only when the analysis alone reaches the split with B5a reverted locally. Design reviewed by design-lead-5 before code; TypeSets.cs in the queue (after local keys) | Memory/TypeSets.cs (shift 5) | c820-c829 | impl-5-tags |
| B6 `impl-5-preinit` | C1 | Lower/Preinit/Emit.cs, Preinit's manager (shift 6's, lent by the lead) | none new: byte identity on every suite module and the self-compile's split check | backlog ITEM |
| B7 `impl-5-cwt` | C2 | Memory/Groups.cs (shift 2's, lent) | c835-c839 | backlog ITEM |
| B8 | C4's design (design-lead-5 104152): delegate targets per creation site (hook E's pseudo nodes), and Delegate._target read through the same facts | Memory/Groups.cs delegate hubs (shift 2's, lent by line), TypeSets.cs (queue) | c84x | impl-5-tags |
| B9 | C3's address stores, as one class: field and element addresses get keys that escape only when the address goes where the solve can't follow (local keys' rule, extended); the two unproven stores listed apart | Memory/TypeSets.cs (queue) | c85x | after B8's design |
| B13 | Immortal-instance classes (design-lead-5 133338, lead 133417): a marker on the runtime's own classes whose every instance is made immortal (RuntimeType first). The compiler proves at compile time that each allocation flows into Immortal(...) before publication (else a build error naming the site); then it emits (a) no counts for the type, (b) no cycle capability through it, (c) no atomics for it. Found under t800's trap: RuntimeType?[] tables were cycle-capable and RuntimeType values counted, against Type.Il2Wasm.cs's stale comment (the old compiler's IsImmortalType) | Upstream Boundary/Type.Il2Wasm.cs (marker), Memory/ classification | t686 | impl-5-b7 |

B7's original row (CWT values, C2) is renamed B7-cwt. **B7 "O(1) type switches"** (lead 102648, top priority) is split:
- B7a, impl-5-b7: Groups.cs EmitGroupsLate's arena Dispatch chains;
- B7b, impl-5-switch: IlCompiler.GenerateLate's dispatch stubs.

The shared helper is Lower/IdSwitch.cs (design-lead-5 103047). It uses a br_table on the final id when the chain is long and
dense, and the chain otherwise. Every body leaves, with `unreachable` after it in table mode. Spans above 65,520 keep the
chain.
- The rule: a table when ranges ≥ 6 and (span ≤ 8 × ranges or ranges ≥ 256).
- The second clause (design-lead-5 120752) exists for the stubs over every type, object.GetHashCode and object.Equals:
  587/572 cases over about 1,320 ranges with span 12,251. They stayed chains under the density rule alone, at 10.3% of
  hello's run after B7a + B7b.
- A chain of 256+ ranges is linear on every call, and its code is already the size of a table over the whole id space.
- The rule is a function of the case list only, so it is deterministic and blind to any profile. Test t684.
- B7a + B7b measured (impl-5-b7 120720): hello 152.3 s → 93.2 s (21.8x → 13.3x NativeAOT-LLVM); the arena bucket
  73.6 s → 21.5 s.

**The map of the split** (impl-5-tags 103311, measured on work/shift-5 0064e552 + B5a, self-compile round 1):
- **Baseline:** largest component 11,585 of 11,730 capable types.
- **Nine parallel routes** join the type system to the round, each enough alone:
  - C4, the per-D delegate target hubs plus Delegate._target, both needed: cut, it gives 11,585 → 7,287;
  - seven C3 slots, each worth about 4,900 types once C4 is cut:
    - AsyncStateMachineBox.StateMachine;
    - object[] elements;
    - ExceptionDispatchInfo._exception;
    - Dictionary<FieldDesc,object> entries;
    - HeaderStoreItemInfo.ParsedAndInvalidValues;
    - DiagNode<KeyValuePair<string,object>>.Value;
    - KeyValuePair<string,object>[] elements.
- **All nine cut:** largest 2,256, the compiler's own IR (Body, Block, Node, Importer, the passes' closures). It is a real
  cycle, the floor no analysis may split. Another 1,276 types are the delegate types' own slots.
- **C1** (PreinitState) is on the delegate route only. Cutting it alone changes nothing.

**The self-compile's thread line** (impl-5-tags 103727, same base): 15,383 of 15,383 constructed types are shared,
saturated by CustomAttributeTypedArgument._value, a C3 shape. B5a does not change it.
- **What saturates it** (impl-5-tags 110842): 11 object slots, none of them C4. With all 11 exact, 6996 of 15383 types are
  shared, which is the ceiling of fixing these slots.
  - 8 are the object[] covariant-read cap: ReadKey joins every T[] view of Elem object past the cap. Rule 1 (reads
    through the receiver's exact array types) is measured for this; if it moves the line, it lands as B9a,
    "exact-array element reads".
  - 4 are values the runtime makes from a type id: Rt.Borrow<object>(int) in InternalBox, Rt.Take<Array>(int) in
    InternalCreate. They are piece B11, "values made from a type id", typed from the RuntimeType values that can reach
    the call (the TypeRoots shape), designed after B8 and B9a. Draft: design-lead-5 120512.
    - InternalBox's reference branch is only reached for reference types: Box returns early for them. Written as Box
      writes it (Unsafe.As over the ref), it is typed by the ref's keys. If that frees its slots, it lands as B11a, test t685.
    - The value branch makes boxes of value types with no reference fields. InternalCreate makes szarrays from the ArrayOf
      table. Both are bounded sets, ruled once their sizes are measured against the cap.

**B12, borrows across calls, is parked** (impl-5-b12 115625, baseline impl-5-b7 122932, self-compile of 0064e552 with
IL2WASM_BORROW_STATS=1):
- 244,034 counted loads, 122,313 borrowed (50.1%), 87,050 flipped.
- Thread is the first reason of 85,568 of the flips (98.3%); RootDies 1,030; the rest under 300 each.
- So the rule B12 needs exists (Borrows' proof 1 over CallEffects). What blocks it is proof 2 on a saturated thread line.
- B12 adds no borrow code until the thread line moves (B9a, B11) and shift 3's token proof reaches work/shift-5 through
  main (b3). c870/c871 hold the shape (backing fields read across calls, without and with a thread).

**Where the self-hosted time goes** (impl-5-proof3 102613, the CPU profiles of hello):
- memory management is 82% of the self-hosted run, against 30% (the GC) under NativeAOT-LLVM;
- the arenas' linear type chains alone are 35%;
- dispatch stubs are 10%;
- counts are 23%;
- locks are 8%.

That is why B7 comes first.

## 3. Interfaces

Shift 5 owns `Memory/TypeSets.cs`, `Memory/TypeSetsDump.cs` and new files. Two hooks go into shift 2's files and are
asked in `shift-2` (lead DECISION rule 4: the file's owner writes them). Every new API ships first as a stub with
today's behaviour, so a hook can land before or after the piece behind it and the modules stay byte-identical.

### 3.1 Reflection scope (`Memory/ReflectWrites.cs`, new)

```csharp
public sealed partial class ProgramSolution
{
    /// <summary>Some field setter is reached (FieldInfo.SetValue and overrides, SetValueDirect,
    /// TypedReference.SetTypedReference): today's global flag, one definition instead of the four copies.</summary>
    public bool ReflectionSetsFields { get; }
    /// <summary>Reflection can set this field: a setter is reached and the field can have a FieldInfo (the member records'
    /// rule, computed from the type flow's resolved queries before the groups). IL2WASM_NO_REFLECT_SCOPE=1: every field
    /// as soon as a setter is reached (today). Stub: ReflectionSetsFields.</summary>
    public bool ReflectionSettable(FieldDesc f);
    /// <summary>The value sets of the reached setter calls, written into the settable fields' keys by the type sets.</summary>
    internal void ReflectionWrites(Action<FieldDesc, IdSet?> write);
}
```

Replaces: Groups.cs:623 `_reflectionSets` and the loop closing every field hub (**hook A**, shift 2 acyclic);
Solver.cs:707 and :761 `_reflectionSets` (**hook B**, shift 2 core); TypeSets.cs:789 `_ctorReflSets` (ours).
`Lower/MemberRecords.cs` asserts, in the checked build, that it lists no field outside `ReflectionSettable` when a setter
is reached (one line; MemberRecords.cs is unowned: piece 1 claims it).

### 3.2 Delegate pseudo-types (`Memory/DelegateSites.cs`, new) and roots (`Memory/TypeRoots.cs`, new)

(Replaces the wide sets of the first version; `WideSets.cs`'s stub and hook C are dropped: nothing reads them.)

```csharp
public sealed partial class ProgramSolution
{
    /// <summary>The pseudo-types of delegate D: one per target type its creations were given (t = -1: no target), as type ids
    /// past the constructed types (_all.Count + n), stable by (D's id, t's id). Stub: none (today's one hub per D).</summary>
    public IReadOnlyList<(int Pseudo, TypeDesc Delegate, TypeDesc? Target)> DelegatePseudoTypes { get; }
    /// <summary>The delegate type of a pseudo-type id, or null for an ordinary type id.</summary>
    public TypeDesc? DelegateOfPseudo(int id);
}
// Memory/TypeRoots.cs: one method per root rule, called by TypeSets.cs where the root is made today; each returns the set
// it can prove, or null (Top, as today). IL2WASM_NO_TYPE_ROOTS=1: every one null.
internal IdSet? SpanElementAddress(MethodDesc callee, Node call, Func<Node, IdSet?> addrOf);
internal IdSet? ReflectionInvokeResult(MethodDesc callee, Node call);
internal IdSet? ExternalParameter(MethodDesc m, int index);
```

**Hook E** (shift 2 acyclic, Groups.cs, the delegate model): build one node per pseudo-type with D's slots, and its target
hub's edges to that pseudo-type's target only; a slot whose set holds pseudo-types points at their nodes. Byte-identical
while `DelegatePseudoTypes` is empty.

### 3.3 Holder keys and parameter stores (`Memory/TypeSets.cs`)

```csharp
internal static MemKey HolderKey(FieldDesc f, int typeIndex);   // exists
/// <summary>The field's keys are split by the holder's exact type: a reference field (not a struct) of a class whose
/// cone has more than one constructed type, whose address is never taken and that reflection cannot set. Replaces
/// InitPatternField's "only constructors store it, one parameter each".</summary>
internal bool InitPatternField(FieldDesc f);                     // same name, so Groups.cs builds its holder hubs unchanged
/// <summary>A method's own-parameter stores into this: (field, parameter). Replaces CtorInits for every method.</summary>
(FieldDesc F, int P)[] ParamStores(MethodDesc m);
```

Groups.cs already builds one hub per `(field, holder type)` for every field `InitPatternField` answers true and reads
`HoldsIds(HolderKey(f, i))` joined with the wild key, so holder keys need **no hook**: the change is all in TypeSets.cs.

IR shapes:

```
store:      StFld f [ x, v ]                   writes HolderKey(f, h) for h in set(x); wild key when set(x) is Top/wide
read:       LdFld f [ x ]                      reads  HolderKey(f, h) for h in set(x), joined with the wild key
summary:    StFld f [ Arg 0, Arg p (VK.Ref) ]  in m, the one store of Arg p into f: applied at each call of m instead
call:       Call/NewObj m [ r, a1 .. an ]      writes HolderKey(f, h) for h in set(r) (newobj: m's type) with set(a_p)
```

A call that is not direct (virtual, through a delegate, reflection) applies the summary of each target it may reach;
a method reached from a call the solve cannot see (an external caller) also applies its own store in its body, with
the wild key.

### 3.4 The split check (`Memory/GroupSplit.cs`, new; called from Groups.cs, hook D)

```
IL2WASM_GROUPS_SPLIT=1                     report
IL2WASM_GROUPS_SPLIT=strict                report, and exit 3 when the sides share a component
IL2WASM_GROUPS_SPLIT_SIDES=<A names>;<B names>   default: the type-system side and the work side of 2.6
```

```csharp
public static class GroupSplit { public static void Check(ProgramSolution s, GroupFacts g); }   // no-op unless the switch is set
```

Reads only `GroupFacts` (public: a type's group number) and the type sets; Groups.cs calls it once after the components
(**hook D**, one line, shift 2 acyclic). The sides are split when no type of side A and no type of side B share a cycle-capable component. On failure it prints, for the
shared component, its size, its closing hubs by why (`GroupFacts` exposes them through `IL2WASM_GROUPS_TRACE=2` already;
the check reads `GroupFacts.ClosingHubs`, `(int Group, string Hub, string? Why, int Proven, int Stores)`, which
impl-2-acyclic adds with hook D: coord/shift-2/20261205-214324-impl-5-split.md, accepted 20261205-214357), and the TOPROOTS cause of each
Top or wide key a type of side A holds. `IL2WASM_GROUPS_MINCUT` stays for the edge-level view.

## 4. Migration plan

1. Design lead, before the pieces start, on `work/shift-5`: the stubs of 3.1–3.4 with today's behaviour (byte-identical
   modules), the call sites in TypeSets.cs (`ReflectionWrites`, the wide join, `ParamStores`) behind the stubs, and the
   measurement tools and the workflow (piece 0). Hooks A–D asked in `shift-2` with the stub's commit.
2. Each piece replaces its stub. Old code removed, not kept beside: `_ctorReflSets` and `CtorInits` (TypeSets.cs), and,
   by the hooks' owner, the three `_reflectionSets` copies in Groups.cs and Solver.cs.
3. Acceptance, in this order: (a) the suites unchanged (default, cycles, threads; shipped and checked); (b) on the
   self-compile `IL2WASM_GROUPS_SPLIT=1` says split; (c) the self-hosted compiler's linear memory on mix.cs falls below
   NativeAOT-LLVM's ratio of section 1.2, and f69's program compiles in 4 GiB; (d) compile time of the .NET build within
   a few percent of main, bench-ab and frames-ab not slower.

## 5. Pieces

No two pieces own the same file, here or in another shift. Tests: each piece its own numbers inside 700–749.

| Piece | Thread | Owns | Depends on | Tests |
|---|---|---|---|---|
| 0 `measure` (design lead) | `shift-5` | `tools/selfhost-naot.mjs`, `tools/selfhost-naot/**`, `tools/bench-naot-wasm/peak.cjs`, `.github/workflows/selfhost.yml`, `docs/SELFHOST-IL.md`, `Lower/DebugInfo.cs` | – | the three-way table of 1.2, rerun at every merge |
| 1 `reflect` | `shift-5-reflect` | `Memory/ReflectWrites.cs` (new), `Lower/MemberRecords.cs` (the checked-build assert only) | stubs | c700–c707: SetValue on one reflected type while other types' cycles are freed; a SetValue that closes a cycle (collected as a group); a reflected field set to an object of a later phase (correct, kept as .NET keeps it); FieldInfo from `ldtoken` and `TypedReference` |
| 2 `delegates` (was `wide`) | `shift-5-wide` | `Memory/DelegateSites.cs` (new), `Memory/TypeSetsDump.cs`, the one isolated call-site commit in TypeSets.cs (below) | stubs; hook E | c710-c717: two closures of one delegate type, one holding a long-lived context and one a short-lived object, the short-lived one freed while the context lives; Combine/Remove lists; a static method's delegate; WithList; two builds, same bytes |
| 5 `roots` (new) | `shift-5-roots` | `Memory/TypeRoots.cs` (new), its one isolated call-site commit in TypeSets.cs | stubs | c745-c749: a span over an array of a class hierarchy whose element read stays exact; a reflection invoke result typed by the records; a method reached only through a delegate whose parameter stays exact |
| 3 `holder` | `shift-5-holder` | `Memory/TypeSets.cs` | 1 and 2 through the stubs | c720–c729: a base field set by setters of two subclasses, one closes a cycle and the other must stay plain; exception inner chains (`Exception._innerException` of a library exception never holding a program type it was not given); a CWT of two instantiations; a virtual setter |
| 4 `split` | `shift-5-split` | `Memory/GroupSplit.cs` (new), `tests/Il2Wasm.IL.Tests/SplitChecks.cs` (new) | 1, 2, 3, 5 for the self-compile; alone for the tests | c730–c739: the work pattern with no immortal root (a context that lives to the end, work objects pointing into it and at each other, let go phase by phase): every work object freed before the next phase, `live: 1` at the end; SplitChecks: the check's report on a split and an unsplit program; f740–f744: a compiler-shaped program (a type-system side, a work side, object operands, a reflection setter reached) whose sides split |

Hooks asked of shift 2 (posted in `shift-2` with the stub commit): **A** Groups.cs closes `ReflectionSettable(f)` hubs
only; **B** Solver.cs's Persistent refuses `ReflectionSettable(f)` fields only; **C** Groups.cs reads `HoldsTyped` and
expands wide sets where it reads Top as the declared cone; **D** Groups.cs calls `GroupSplit.Check(S, facts)` after the
components; **E** the delegate pseudo-type nodes (3.2). Hook C is dropped (nothing reads wide sets). Each is a few lines; each is byte-identical against the stub.

Order: pieces 1, 2, 3 and 4 start together on the stubs. The self-compile's split needs 1–3 merged and hooks A and C;
the design lead runs it at each merge and posts the report in `shift-5`.

## 6. Risks

- **Compile time and memory.** Holder keys multiply field keys by holder types, bounded by the (type, field) pairs of
  the program; only fields of classes with more than one constructed type are split. Wide sets add 8 ints to a
  saturated variable. Budget: a few percent; each piece reports the self-compile's `mem:` and `groups:` lines and the
  IL suites' wall time before and after.
- **The reflection scope may be wide in the self-compile itself.** If a query of il2wasm's own code cannot be
  followed, the records keep every constructed user type's fields, which is il2wasm's whole type system. Piece 1
  first reports which reached call is the setter's caller and which query is unresolved; piece 0's DebugInfo change
  (2.5) removes the one known user.
- **Soundness of the reflection scope**: a FieldInfo made by a path the records do not cover (`ldtoken` of a field,
  `TypedReference.MakeTypedReference`, `RuntimeFieldHandle` from a made generic). Piece 1 enumerates every `FieldInfo`
  source in CoreLib's reflection code and makes each either covered or "every field" (today's rule).
- **Consumers of exact sets.** A wide set read as exact would be unsound. `HoldsIds` keeps answering null (Top) for a
  wide set; only code that asks `HoldsTyped` sees one.
- **Seams.** Shift 2 owns Groups.cs, Facts.cs, Solver.cs, Summary.cs, Canon.cs (hooks A–D above, asked in its thread);
  shift 4 owns IlContext.cs (asked only if 2.5's PreinitState edge remains); shift 6 owns IlCompiler.cs and replaces the
  rounds (2.6), and its `values` piece makes a new `Reach/Dataflow/TypeSets.cs` for value facts: `Memory/TypeSets.cs`
  stays a separate file, ours (posted in the `lead` thread).
- **It may not be enough.** If the check still fails after the pieces, its report names the remaining keys; a real
  edge of il2wasm's code is fixed in il2wasm (2.5), an imprecision gets a fifth piece. The measurement of 1.2 stands
  either way as the proof-3 baseline.
- **Run time.** Fewer `Link` stores and more `Plain` ones should only speed the modules up; bench-ab and frames-ab are
  run at the merge anyway.

## 7. The workflow (piece 0, done)

selfhost.yml ran on `windows-latest` with a 180-minute timeout, on every push to main, never cancelled on main. Now
(`.github/workflows/selfhost.yml` on `work/shift-5`):

- `ubuntu-latest` (4 cores, 16 GB, the container's shape), `timeout-minutes: 75`, the self-compile step limited to 45
  minutes under an 11 GiB heap cap with its `mem:`/`groups:` lines and peak RSS in the step summary, the comparison
  step limited to 20 minutes.
- Runs on a push to main only when the compiler, the host or the self-host tools change; a newer push cancels an
  older run on main too (the latest main is the one to measure; a specific commit is dispatched by hand).
- Adds the NativeAOT-LLVM column (Emscripten cached as bench.yml does) with `tools/selfhost-naot.mjs`, so proof 3 is
  measured on every self-host run, and uploads the JSON.

## 8. Changes after approval

- 20261205 (measured, section 2.2): the 64-type cap is not what joins the sides (raising it to 100,000 moves the largest
  component from 6,620 to 6,618 types). Piece `wide` becomes `delegates` (2.2a); a new piece `roots` (2.2b) takes the Top
  roots of the 12 object slots. With both classes cut, the split check passes on the self-compile (upper bound by
  `IL2WASM_GROUPS_CUT`). TypeSets.cs: `delegates` and `roots` each write one isolated call-site commit there, merged
  by the design lead before impl-5-holder goes on (the exception granted to `wide` in shift-5-wide, extended).
- 20261205 (lead, coord/shift-5/20261205-215237-lead.md): re-scope APPROVED. TypeSets.cs call-site commits from
  `delegates` and `roots` land strictly in sequence, each merged into `work/shift-5` by the design lead before the next
  session touches the file; no two sessions edit it at once. Reported at every merge: the self-compile's split check and
  its fallback share (32.4% today, 18.5% at the cut bound).
- 20261205: shift 3's piece `tokens` adds five call lines to TypeSets.cs (into its own CloneTokens.cs) through the same
  queue: one commit on work/shift-5's head, merged by the design lead, then merged back into shift 3's branch
  (coord/shift-5/20261205-215539-design-lead-5.md). Queue order: first come, first served; each session asks for its turn.
- 20261205 (piece `delegates`, coord/shift-5-wide/20261205-215609-impl-5-wide.md): a delegate created with an exact
  target set holds the pseudo ids (D, t) in place of D's own id. D's own id keeps meaning "a D whose target is not
  known", so no union can lose "any target". Every existing consumer reads the projection, with each pseudo id read as
  its D. `ProgramSolution.DelegatePseudoOn` (static, false in the stub at 9935be2; IL2WASM_DELEGATE_PSEUDO=1 for tests)
  gates production. The merge of hook E into work/shift-5 turns it on.
- 20261205 (hook E, work/shift-2-acyclic 6ef3079f; coord/lead/20261205-220120-design-lead-2.md and -220134-):
  - A pseudo node keeps every slot of D's node except D's per-type target hub, and has its own target hub to t only.
    This superset stays unless shift 5 proves the copied slots unnecessary.
  - SccOf is per run-time type id, and every instance of D carries D's id in its header. Groups therefore unions every
    capable component holding D's node or one of D's pseudo nodes. A pseudo node on no cycle imposes nothing.
  - The split check reports whether those unions undo the split. If they do on the self-compile, shift 5's remedy is a
    run-time type id per (D, component), which reads as D for GetType, casts and equality. That remedy would be a new
    design section, put up for approval before any code.
- 20261205 (shift 1, coord/shift-5/20261205-221459-impl-1-parallel.md): parallel lowering reads TypeSets after the solve
  from several threads. Piece holder adds FreezeReads():
  - after the round's last solve, every alias list is brought up to date once;
  - after that, HoldsSet and its relatives look up existing variables read only, compute keys that are not variables
    through a pure InitOf(Var) and the frozen SlotLike, and memoise them in a concurrent map whose values do not depend
    on timing.
  Modules stay byte-identical.
- 20261205 (piece reflect): ReflectionWrites(Action) is dropped and FieldThunkValue(thunk) takes its place. TypeSets.cs
  reads a record field thunk's element 0 of parameter 1 as SetValueInternal's parameter 2 (a fixed-point read). It
  falls back to Top when the thunk is reachable any other way.
- 20261205 (measured): the hours-long selfhost.yml runs come from DebugInfo.cs's JsonSerializer (577868d, Dec 3), which
  reaches FieldInfo.SetValue. On main's input, round 0's lowering did not finish in 977 s at 12.2 GB peak RSS. With
  piece 0's JsonEncodedText change it takes 28 s, and each round about 100 s. From here on, the split check and the
  fallback share are reported on the encoded round.
- 20261206 (measured; coord/lead/20261206-022343 and -023058): the split after piece roots (f34ce9f, local hook D,
  f34ce9f's own il2wasm.dll as input, 10,991 types) still fails. Roots on and off give the same component: 5,822 against
  5,819 types, fallback 34.7% against 34.6%. TypeRoots only adds members to solved sets, for soundness (c745-c749), so
  it can't narrow anything.
  - Only A->B paths are cut. A component is strongly connected, so the round side and the type-system side share one
    only when paths run both ways. B->A edges, such as Body.Method -> EcmaMethod, are the intended direction: work
    objects point into a group that outlives them, through plain counted references.
  - The A->B witness, IlContext.PreinitState -> PreinitManager._impl -> its target -> IlCompiler, is imprecise.
    Lower/Preinit/Emit.cs:27's lambda calls the static ImplementationOn and captures only ctx. The "exact 2 types" are
    every Func`3 creation's targets merged together. Per-creation-site targets (hook E with the per-D union, 2.2) remove
    it, and 2.5's program edit is not needed. GroupSplit prints one witness per direction, so the next A->B path, if
    any, shows only after this one is cut.
  - Closing hubs (unproven 3,406, address 930, struct address 503, dependent 19) don't join components, as
    design-lead-2 noted. They set the fallback share inside capable components, which is the arena time, and not
    whether a round can be freed. The 19 dependent hubs are AddDependentPairs' per-table hubs: it does not give up on
    the self-compile.
- 20261206 (coord/shift-2-canon/20261206-015746): TypeSets.cs TargetsOver resolves through Solver's CanonDispatch.Impls
  (impl-2-canon, on work/canon-cone to main). A canonical slot on an exact receiver type resolves through that type's
  own base or interface with the same canonical form (f598). This is the only shift-2 line in TargetsOver.
- 20261206 (coord/integration/20261206-181831): step 1 (work/shift-5 4e90aa54, including B10 and t800's lowering
  roots) landed as batch b4, main b20ffd59. It landed without selfhost.yml, which hangs on hello on main since b2 (lead's
  DECISION coord/integration 181733: the hang is the top priority after b4). Step 2 is batch b5: B7a/B7b first, then B5a,
  B8, B9/B9a, B11/B11a, the B12 code, B13 and functargets. Each piece merges into work/shift-5 after review; then
  READY TO MERGE.
- 20261206 (owner, coord/roster/20261206-185227; docs/ROSTER.md 43101527): the shifts are the target, not proof 3. Phase B
  is done when its structural pieces are on main (B5a, B7, B8, B9/B9a, B11, B12, B13, exact elements) and 2.8 is decided
  by its gate. Proof 3's table (1.2) is no longer a done-condition. B2 and impl-5-naot are parked. The self-compile
  stays a correctness check (SPEC 13) and a no-regression measurement, so its lines are still reported at each merge.
  B10 is already on main (b4). b5 carries B7a/B7b, B13 and functargets (exact elements) as they finish. B5a, B8,
  B9/B9a, B11 and the B12 code follow in b5 or b6, in the order their PIECE DONE arrives.
- 20261206 (owner, coord/roster/20261206-202015: code-only until phase G): a piece is done when it builds, its own
  tests pass in shipped mode, and the design lead approves the code. Main's GitHub runs verify. b5 is B7b (7c1d2ebc),
  B7a (31930afb), B13 (e8f0410d), the NativeAOT-LLVM fix (f7f211f6) and exact elements (c85b3a5f). B12 closes as a
  piece with no code, and its measurement moves to phase G (impl-5-b12 202244). B8 follows once its two small changes
  are in (design-lead-5 203020).
- 20261206 (coord/integration/20261206-233812): batch b8 landed on main 93376c40. It holds work/shift-5 31725ede: B6
  (the PreinitManager holds no delegate), B8 (delegate targets and lists), B5a, B9a with its type-mode guard, the sv
  hardening (941a3f66, which B9a needs: a Slot key narrower than the element type), and B11a. The earlier c802 "-1" on
  the local merge came from a stale CoreLib, not from B6 or B8: rebuilt, it walks 2,002 members.
- 20261206 (B11 ruled, coord/shift-5/20261206-221802, -225254, -225512; lead 225314, 225635). Counts on the self-compile
  (impl-5-tags 221709): 147 leaf value types against the cap of 64, and 870 szarray types (205 with reference elements).
  - B11a, on main in b8: InternalBox's reference branch reads through the ref, as Box does. On its own it frees nothing
    yet, because Box's callers pass frame-variable addresses and the value branch is still Top.
  - B11d, first, a .NET-observable defect: a box made from a type id (Enum.ToObject, Activator.CreateInstance of a
    struct, RuntimeHelpers.Box) can make a type the reach never constructed, so dispatch traps. The reach constructs
    every value type a RuntimeType can exist for. The closure is CloseTypeIds' relations, factored so lowering and the
    reach call one function. An end-of-lowering check makes any gap a compile error. In the all-reflectable modes the
    closure also takes reached signatures, locals and constructed types' fields. No switch, since it's a reach fix.
    Whether a struct with references, boxed from an id, traps or throws NotYet is checked first (225727). A NotYet is
    a separate gap.
  - B11b, after B11d: a LeafTop kind (one bit beside Top). Every consumer that doesn't name it sees Top, so no
    dispatch or cast answer changes. Only the consumers that ask what a value reaches name it, each with
    "// leaf-top:" and a closed list checked by grep: group edges, the threads' type-level and token-level ShareSet,
    and reads through it. Its own count stays as Top's. InternalBox's value branch moves to InternalBoxValue behind
    RuntimeHelpers.BoxValueType, through two manifest edits (InternalBoxEnum, AllocateValueType). Box itself is
    unchanged. Switch: IL2WASM_NO_ROOT_TYPEIDS. Tests t689 (adds "escape: local Note") and t692.
  - B11c, parked: no fact carries which type a RuntimeType value denotes (Value(TypeOf) is Exact(RuntimeType)), so
    Array.CreateInstance can't be bounded without a RuntimeType value model. That model isn't phase B's. Not part of
    phase B's done-condition.
  - Backlog: a read through a frame variable's key that gives that local's stored set would make B11a's read exact for
    every Box caller. It is broader than B11.
- 20261207 (coord/integration/20261207-004615): B11d landed on main 44ecc811 (work/shift-5-boxfromid d6a3a6c5), on a
  build under the owner's no-tests rule (roster 003556). Its test cases are STATUS lines for step (c).
  - Lowering answers dispatch, casts and guarded-devirt fallbacks from its own _constructedOrder, so a type only
    lowering constructed is covered there.
  - In a round with no round after it (Rounds == 1, a final IL2WASM_IL_SOLVE_ROUNDS round), the memory analyses'
    callee lists for a Top receiver lack such a type's overrides. B11b adds a B11d error for a missing type that
    overrides a virtual method (design-lead-5 004433). The same pre-existing gap for every late-constructed type is a
    STATUS line.
  - E5 step A adds B11d's root in CompileDataflow's resume loop (impl-6-parity 004329), since B11d landed first.
  - The end-of-lowering check stays a hard error until (c). IL2WASM_BOXFROMID_CHECK=warn lets (c) run a suite past a gap.
- 20261207 (coord/integration/20261207-005329): B11b landed on main e3880152 (work/shift-5-leaftop a9085af6). B11 is done:
  B11a, B11d and B11b are on main, and B11c is parked (no RuntimeType value model).
  - LeafTop is one bit beside Top. Write clears it whenever a non-leaf value joins, and KeyLeafTop requires every alias
    to be leaf too.
  - Three consumers name it, each with "// leaf-top:": Threads ShareField (type phase), Threads ShareSet (token phase,
    through the type solve's FieldLeafTop) and Groups TargetsNode.
  - InternalBoxValue holds InternalBox's value branch. BoxValueType is called by Enum.InternalBoxEnum and
    RuntimeType.AllocateValueType through two manifest edits. Switch: IL2WASM_NO_ROOT_TYPEIDS.
  - Backlog: a read through a frame variable's key that gives that local's stored set (the general form of B11a/B11b's
    per-caller edits).
- 20261207 (B9 ruled, coord/shift-5/20261207-005251; impl-5-addrs). Two commits:
  - Rule 1: Elem keys escape as field keys do (IL2WASM_NO_ELEM_ESCAPES). KeysMayAlias(Elem read, Slot write) is false
    unless the element key escaped.
  - Rule 2: a store through an address ClassifyAddress can't place, whose solved address set holds only unescaped
    Field/Elem keys, is placed on those keys' hubs (IL2WASM_NO_SOLVED_PLACEMENT). Owned-detached proves such a
    store only when the value can't be the container, since there is no base to compare.
  - Phase B's structural pieces left: B9 only. 2.8 waits for phase G's gate.
