# Shift 5: the self-hosted compiler's memory and speed against NativeAOT

Design lead: `design-lead-5`. Branch `work/shift-5`. Thread `shift-5`. Test range 700–749 (all prefixes).
Status: **DESIGN READY**, waiting for the lead's review. This file is the single source of truth for the shift; the
implementers' questions are answered here.

## 1. The problem, measured

Container: 4 cores, 15 GB, Linux, .NET SDK 11.0.100, Node 24.23, Emscripten 3.1.56. Every number below came from that
container on 2026-12-05. The commands are in section 1.4.

### 1.1 The three builds of il2wasm

| Build | How | Size | Built in |
|---|---|---|---|
| .NET (JIT) | `dotnet build -c Release` | – | – |
| NativeAOT-LLVM wasm | `dotnet publish tools/selfhost-naot/il2wasm-naot.csproj -c Release` (net10.0, browser-wasm, ILCompiler.LLVM 10.0.0-rc.1) | 46 MB wasm + 132 KB JS | 96 s |
| self-hosted | il2wasm compiles itself (docs/SELFHOST-IL.md), `--max-pages 65536` | SELF_SIZE | SELF_TIME, peak SELF_PEAK (`DOTNET_GCHeapHardLimit` 11 GiB) |

NativeAOT-LLVM's build gives the .NET build's module byte for byte on both samples (`all the same`).

### 1.2 Compile time and peak memory, same inputs, same Node (SPEC proof 3)

`node tools/selfhost-naot.mjs --self il2wasm.self.wasm tools/selfhost-il/Samples/hello.cs tools/selfhost-il/Samples/mix.cs`

MEASURE_TABLE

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
A `FieldInfo` exists at run time only for a field whose metadata the module keeps for reflection (the reflection
tables `Lower/` emits: the fields of the types whose `GetFields`/`GetField`/`TypeInfo.DeclaredFields` the reach phase
kept). So:

- `ReflectionSettable(FieldDesc f)`: f is in the kept reflection field table **and** SetValue (or
  `SetValueDirect`, `FieldInfo.SetValue` overrides, `TypedReference.SetTypedReference`) is reached. Every other field
  is out of reflection's reach.
- The type sets model the write: the value argument's set of every reached SetValue call flows into the key of every
  settable field whose declared type admits it (today it is not modelled at all: the closing was the only defence).
- Groups closes only settable fields' hubs; constructor contexts and Persistent are refused only for them.

Sound because a field with no `FieldInfo` cannot be named by reflection (no `RuntimeFieldHandle` for it is in the
module). `IL2WASM_NO_REFLECT_SCOPE=1` gives today's rule.

### 2.2 Typed edges 2: a saturated set widens to the cones it came from, not to the declared type's cone

A memory type set past 64 types becomes Top (`TypeSets.cs` line 444), and Top is read as the slot's declared cone. For
an `object` slot that is every type: `Node.X` (an IR operand: method, field, type, string, boxed constant), the
dependent handles of `ConditionalWeakTable<object,object>`, `Task.m_stateObject`, `Dictionary` entries with object
values. These are most of the edges back from the type system to the round.

New lattice element between an exact set and Top: **a wide set**, the union of at most 8 cones. When a join exceeds
the cap, its members are grouped by their least common ancestor below `object` (the nearest class that is not
`object`, `ValueType` or `Enum`; an array by its element type's cone; a boxed struct by itself; an interface-only
type keeps `object`): `{cone(TypeDesc), cone(MethodDesc), cone(FieldDesc), string, box(int), …}`. Past 8 cones it is
Top as today. Joins keep the cones minimal (a cone contained in another is dropped). The groups graph reads a wide set
as the union of its cones filtered by the declared type, exactly as it reads Top today with one cone.

Monotone (the order is exact ⊂ wide ⊂ Top, and a join only goes up), bounded (64 types, then 8 cones, then Top), so the
fixed point and determinism hold. It is the class-hierarchy abstraction that NativeAOT's and RyuJIT's devirtualization
use for a receiver they cannot pin down (the nearest base class), applied to the memory sets.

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

### 2.4 Typed edges 4: the canonical form of shared generic code

`ConditionalWeakTable<K,V>.Container` is analysed in its canonical form (`Container<__Canon,__Canon>`, printed as
`<object,object>`), so the dependent handles of every CWT in the program are one hub, though the CWT itself got "one
dependent hub per instantiation". The same holds for any generic class whose shared code stores into a slot of its own
type. Rule: a slot's key in canonical code is the instantiation's key when the holder's exact type is known (the
holder-typed keys of 2.3 give it: the holder's exact type is the instantiated type), so 2.3 subsumes this; the piece
only has to make Canon's bodies write through the holder's instantiation, which the reach phase knows
(`Canon.cs`).

### 2.5 What remains real, and the program

After 2.1–2.4 any remaining path from the type system to the round is a real edge of il2wasm's own code, which .NET
would keep too. The known candidate: `IlContext.PreinitState` (typed `object`) holds the `PreinitManager` that round 0's
`IlCompiler.PreMgr` makes. It holds only compilation-scoped data (substitutions and a delegate over the context), so
with typed edges it should not reach the round; if the split check (3.4) still finds it, the field gets its own type
(`PreinitManager?`) and its lambda stops capturing anything round-made. That is a change to il2wasm's code, not to the
compiler's rules, and it changes no output.

### 2.6 What this does not do

- No immortal roots for `IlContext`: strict liveness stands (the owner's ruling), and the split makes them unneeded.
- No run-time change: `Runtime.cs`'s arena code is untouched; fewer stores reach it.
- Not shift 2's work: ownership inference decides counts of non-group objects. This shift changes the **type graph**
  (what can hold what), which shift 2 reads but does not own. The interface with shift 2 is `IdSet`/`HoldsIds`; a wide
  set (2.2) is new to it, and is posted in the `lead` thread before it lands so shift 2 can read it (section 6).

## 3. Interfaces

### 3.1 Reflection scope (`Memory/ReflectWrites.cs`, new)

```csharp
public sealed partial class ProgramSolution
{
    /// <summary>Reflection can set the field: a FieldInfo for it can exist (the module's reflection field table keeps it)
    /// and a field setter (FieldInfo.SetValue, SetValueDirect, ...) is reached. IL2WASM_NO_REFLECT_SCOPE=1: every field
    /// as soon as a setter is reached (today's rule).</summary>
    public bool ReflectionSettable(FieldDesc f);
    /// <summary>Some field setter is reached (today's global flag, one definition instead of three copies).</summary>
    public bool ReflectionSetsFields { get; }
    /// <summary>The reached setter calls' value arguments, for the type sets: (call node, method) pairs.</summary>
    internal IReadOnlyList<(MethodDesc M, Ir.Node Call)> ReflectionSetterCalls { get; }
}
```

Replaces: Groups.cs:623 `_reflectionSets` and its loop closing every field hub; TypeSets.cs:789 `_ctorReflSets`;
Solver.cs:707 and :761 `_reflectionSets`.

### 3.2 Wide sets (`Memory/Facts.cs`, `IdSet` and `SetPool`)

```csharp
public sealed class IdSet
{
    public bool IsWide { get; }            // Items are cone roots (type ids), not exact types
    public int[] Items { get; }            // exact: the types; wide: the cone roots, sorted, at most WideCap
}
public sealed class SetPool
{
    public const int WideCap = 8;
    public IdSet? JoinCapped(IdSet? a, IdSet? b, int cap, Func<int, int> nearestBase, Func<int, int, bool> inCone);
    /// <summary>Every exact type a set admits (a wide set's cones expanded, filtered by the declared cone); null: Top.</summary>
    public IReadOnlyList<int>? Expand(IdSet? s, IReadOnlyCollection<int> declaredCone, Func<int, IReadOnlyList<int>> cone);
}
```

Null stays Top everywhere. Every consumer that reads `IdSet.Items` as exact types must either call `Expand` or treat a
wide set as Top (the safe default: a consumer that has not been taught wide sets calls `s is { IsWide: true } ? null :
s`, through one helper `ProgramSolution.ExactOrTop(IdSet?)`). The groups graph (`TargetsNode`) expands.

### 3.3 Holder-typed keys and store summaries (`Memory/TypeSets.cs`, `Memory/Summary.cs`)

```csharp
// TypeSets.cs
internal static MemKey HolderKey(FieldDesc f, int typeIndex);           // exists; now for every split field
internal bool SplitByHolder(FieldDesc f);                              // replaces InitPatternField for the groups graph
public IdSet? HoldsIds(MemKey k);                                       // unchanged: per holder key or wild key
// Summary.cs: MethodSummary
public (FieldDesc F, int Param)[] ParamStores;                          // replaces TypeSets.CtorInits
```

IR shape the summary matches (after SSA, any method):

```
StFld f [ Arg 0 (this), Arg p (VK.Ref) ]       // one such store per (f, p), no other store of Arg p's value into f
```

### 3.4 The split check (`Memory/Groups.cs`)

```
IL2WASM_GROUPS_SPLIT=<side A names>;<side B names>   (default: MINCUT's sides)
```

After the components: if any type of side B is reachable from side A, print `groups-split: FAIL` and, for each path's
last three hubs, the hub, its key, why its set is what it is (`S.TopCause(key)`: exact, wide, Top and the TOPROOTS
root cause). Else `groups-split: ok, side A in component(s) .., side B in ..`. With `IL2WASM_GROUPS_SPLIT_STRICT=1` a
failure fails the build (exit 3), for the self-host workflow.

## 4. Migration plan

1. Lead's prototype on `work/shift-5` (before the pieces start): the interface stubs of 3.1–3.3 with today's behaviour
   behind them (`ReflectionSettable` returns the global flag; `IsWide` is always false; `SplitByHolder` is
   `InitPatternField`), so the four pieces build on the same names and land in any order. Also the measurement tools
   and the workflow (section 5, piece 0, done by the lead).
2. Each piece replaces its stub. Old code removed, not kept beside: `_reflectionSets` (three copies), `_ctorReflSets`,
   `CtorInits`, `InitPatternField` (folded into `SplitByHolder`), the `delegate-field per-holder` branch in Groups.cs
   that duplicates holder hubs.
3. Acceptance: on the self-compile, `IL2WASM_GROUPS_SPLIT` says ok in every round; the self-hosted compiler's linear
   memory on mix.cs and on f69's program stops growing with rounds; the .NET build's suites unchanged.

## 5. Pieces

No two pieces own the same file. Tests: each piece its own numbers inside 700–749.

| Piece | Thread | Owns | Depends on | Tests |
|---|---|---|---|---|
| 0 `measure` (design lead) | `shift-5` | `tools/selfhost-naot.mjs`, `tools/selfhost-naot/**`, `tools/bench-naot-wasm/peak.cjs`, `.github/workflows/selfhost.yml`, `docs/SELFHOST-IL.md` | – | the three-way table above |
| 1 `reflect` | `shift-5-reflect` | `Memory/ReflectWrites.cs` (new), `Memory/Solver.cs`, the reflection table query in `Lower/` it reads (read-only) | stubs | c700–c709: a program reaching SetValue on one reflected type whose other types' cycles are freed; a SetValue that writes a cycle (must be collected as a group); a reflected field set to a round object (must stay correct) |
| 2 `wide` | `shift-5-wide` | `Memory/Facts.cs`, `Memory/TypeSetsDump.cs` (dumps print wide sets), every `ExactOrTop` call site outside TypeSets.cs and Groups.cs | stubs | c710–c719: object-typed slots holding more than 64 types of two hierarchies; a cycle through such a slot (still collected); determinism (two builds, same bytes) |
| 3 `holder` | `shift-5-holder` | `Memory/TypeSets.cs`, `Memory/Summary.cs`, `Memory/Canon.cs` | 1's interface (stub), 2's interface (stub) | c720–c729: a base class field set by setters of several subclasses, one subclass forms a cycle and another must be plain; exception inner chains; a CWT of two instantiations |
| 4 `groups` | `shift-5-groups` | `Memory/Groups.cs`, `tests/Il2Wasm.IL.Tests/GroupChecks.cs`, `Types/IlContext.cs`, `Lower/Preinit/Emit.cs` | 1, 2, 3 interfaces | c730–c739: the round pattern (a context, rounds that point into it and at each other, no immortal root): every round object freed before the next round; GroupChecks for the split check; f740–f745: the self-compile's split as a test (the IL tests' compile of a reduced compiler-shaped program) |

Pieces 1–3 change sets and keys; piece 4 reads them and owns the check that says whether the split holds. Pieces 1, 2
and 3 can be verified alone with the suites; the self-compile's split needs all four, and the design lead runs it as
the pieces merge.

## 6. Risks

- **Compile time and memory.** Holder keys multiply field keys by holder types (bounded by the number of (type, field)
  slots of the program: about 10,660 types here). Wide sets cost little (8 ints). Budget: a few percent; each piece
  measures the self-compile's `mem:` and `groups:` lines before and after, and the IL suites' wall time.
- **Soundness of the reflection scope**: a FieldInfo made by a path the reflection table does not cover (e.g.
  `RuntimeFieldHandle` from `ldtoken` of a field, `TypedReference.MakeTypedReference`). Piece 1 enumerates every
  `FieldInfo` source in CoreLib's reflection code and makes each either covered or "every field" (today's rule).
- **Consumers of exact sets.** A wide set read as exact would be unsound. Mitigation: the stub of 3.2 makes `Items`
  of a wide set throw in checked builds of the compiler (`IL2WASM_WIDE_CHECK=1`), and `ExactOrTop` is the default for
  every consumer piece 2 does not teach.
- **Shift 2 overlap.** Shift 2 rewrites ownership inference, which reads the type sets. Wide sets and holder keys
  change what `HoldsIds` returns (more precise, never less sound). Posted to the `lead` thread with this design.
- **It may not be enough.** If the split check still fails after the four pieces, the report names the remaining
  hubs; a real edge of il2wasm's code is fixed in il2wasm (2.5), an imprecision gets a fifth piece. The measurement
  of 1.2 stands either way and is the proof-3 baseline.
- **Run time.** Fewer `Link` stores and more `Plain` ones only speed the modules up; bench-ab and frames-ab are run on
  the merge anyway.

## 7. The workflow (piece 0)

selfhost.yml ran on `windows-latest` with a 180-minute timeout, on every push to main, never cancelled on main. Now:

- `ubuntu-latest` (4 cores, 16 GB: the container's shape; the self-compile measured in 1.1 fits), `timeout-minutes: 75`,
  the self-compile under `timeout 2700` and `DOTNET_GCHeapHardLimit` 11 GiB, the self-hosted runs under
  `node tools/watch-run.mjs` limits.
- Runs on push to main only when `src/**` changes, and a newer push to main cancels an older run (the latest main is the
  one that matters; the integrator dispatches it by hand when it needs a specific commit).
- Adds the NativeAOT-LLVM column (Emscripten cached as bench.yml does) and writes the three-way table to the step
  summary, so proof 3 is measured on every self-host run.
