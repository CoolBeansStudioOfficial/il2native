# Self-hosting the IL front end (SPEC 10, 13)

il2wasm (`src/Il2Wasm.Cli`, with its compiler assemblies) compiled by itself to WebAssembly, and run on a
program. Its output module is compared with the .NET build's byte for byte (`tools/selfhost-il.mjs`).

## Recipe (Windows, Git Bash; the numbers are from the desk machine, 24 cores, one heavy job at a time)

1. `dotnet build -c Release src/Il2Wasm.Cli tools/selfhost-il/Csc`
2. `node tools/build-corelib.mjs` (the framework: `artifacts/framework`; rebuilt whenever
   `Upstream/System.Private.CoreLib` changes, a stale one fails with "CoreLib has no ...")
3. The self-hosted compiler, by the .NET build:

       DOTNET_GCHeapHardLimit=0x300000000  (12 GB: the compiler's own heap on this program)
       il2wasm src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll -o il2wasm.self.wasm --max-pages 65536
       (IL2WASM_FRAMEWORK=artifacts/framework, or --framework)

   - `--max-pages 65536`: the module's largest memory, 4 GiB (the default is 1 GiB, and the compiler's own
     working set on a real program needs more: "OutOfMemoryException" after 25 s with the default).
   - Output: 12.96 MB. Built in 393 to 503 s (633 s on a loaded machine), peak 7.9 to 8.5 GB of private bytes with the
     12 GB heap cap, six rounds (`IL2WASM_MEM_TRACE=1` reports each phase).
   - `IL2WASM_NAMES=1` adds the function names to the module (traps then name the compiler's method); it changes
     the module, not the programs it compiles.
4. Run it (node; the module sees the host's files under one root, `IL2WASM_FS_ROOT=C:/`, so paths are given without the
   drive):

       IL2WASM_FS_ROOT=C:/ node --stack-size=4000 host/run.mjs il2wasm.self.wasm main -- \
           /path/prog.dll -o /path/prog.wasm --framework /path/artifacts/framework

   Do not set `IL2WASM_MEM_TRACE` for this run: the trace reads `Process`, which is not available in the module.
5. The comparison, for several programs at once: `node tools/selfhost-il.mjs --il2wasm il2wasm.self.wasm
   --times a.cs b.cs` (Roslyn builds each DLL, the .NET build and the self-hosted build each make the module, the
   modules must be equal; `--csc il2wasm-csc.wasm` compares Roslyn's own DLL the same way). The programs are plain
   `static int Main`; the conformance programs with `[UnmanagedCallersOnly]` entries are not entry points for csc.

The self-hosted module is run with `IL2WASM_PROCESSORS=1` (tools/selfhost-il.mjs sets it): it has no threads yet, and the back end's
`Parallel.For` over the functions (`WasmModule.EachFunction`) would otherwise ask the host for a thread the module cannot make
(`__thread_entry is not a function`). The passes then run in order, to the same module.

Limits for any of these: the heap cap above, a timeout and a cap on private bytes (`node tools/watch-run.mjs`), and
one heavy job at a time.

The sections below are the measured history of the self-host work. Scripts they name other than tools/selfhost-il.mjs,
tools/selfhost-roslyn.sh, tools/csc-cmp.sh, tools/csc-wasm.sh and tools/wasm-stack.mjs, and the homelab build machine,
were retired on 2026-12-05 and are in git history.

## Measured

| program | .NET build | self-hosted | same module |
|---|---|---|---|
| hello world (237,876 B) | 6.5 s | 40.3 s, 0.56 GB | yes |
| f01 generic virtual (383,578 B) | 10.9 s | 71.8 s | yes |
| f10, f16, f22 (239,655 / 297,131 / 246,287 B) | 7.5 to 9.1 s | 45.7 to 53.7 s | yes |
| f30 loop phi root (247,366 B) | - | 60 s, 0.54 GB | yes |
| XName, XNamespace, XElement (722,761 B) | - | 161 s, 1.2 GB | yes |
| f69, System.Xml.Linq reached (native 56 s, 1.5 GB) | 56.5 s | OutOfMemory at 785 s: the 4 GiB of a wasm32 memory | no |

## Found on the way

- A module's declared memory maximum (`--max-pages`).
- The weak-target idiom (docs/IDIOMS.md): System.Xml.Linq's `XNamespace` read its own weakly held object back in a
  loop; under counting the object was gone, and the compiler's ILLink-substitutions XML load (`XDocument.Load`) ran
  into freed objects (a dispatch on a type id 0, shown as `unreachable` in `Decoder.Convert`).

## Round 3 (2026-11-29): Roslyn built, the Defer bug, the round leak

**Roslyn (tools/selfhost-roslyn.sh, tools/hl-detach.sh, homelab).** il2wasm-csc compiles to a 27.4 MB module (41.7 MB with
names) in 2,241 s (1,964 s on a quiet machine), peak 10.65 GB private (8.7 GB without the first round's extra), nine rounds,
133,728 to 118,090 methods. Per round (seconds): reach 42-53, type sets 13-15, groups 5-6, signatures 5-7, lower 132-184 (lower
is 65% of the build, reach 19%, type sets 5.5%); generate late 62, encode 44. NativeAOT-LLVM builds the same compiler in
80 s and 8.7 GB. The module compiles 20 small programs (LINQ, records, patterns, iterators, async, try/when, generics,
tuples, formatting; tools/csc-cmp.sh) to the .NET build's DLL, byte for byte except the bytes derived from the PDB hash;
the PDB differed only by CoreLib's informational version, now the stock pack's (tools/BuildCoreLib).

**Rt.Defer (found by Roslyn's `new[]{1.5,2}.Sum(s => s*2)`, and the self-hosted compiler's hang under S2's defaults).** Defer took
its queue slot, then ran FinPrepare, whose Retain can end another group's destruction (S2's drop check): that destruction was
deferred into the same slot, or grew the queue under the held pointer. The entry was overwritten: RunDeferredDestroys spun in
Rt.FinNext (a list that never ends) or read a garbage entry ("memory access out of bounds"). Fixed: FinPrepare first. Found with
the inspector stack of the spinning module (tools/wasm-stack.mjs, a names build) and the checked build's ring of the last 32
deferrals (entry address, read back). Main's cd7e24ad and de794b2d hang the self-hosted compiler on hello without it
(tools/selfhost-bisect.sh is the gate: 142 s with the fix, module byte-identical to the .NET build's).

**The round leak (SPEC 4.3, the self-hosted compiler's memory).** tools/selfhost-hello2.sh (phase level 2 names the tracked
objects still alive at each mark): every round's IlCompiler and signatures object (c0..c7, s0..s7) stay alive to the end, on
hello (heap in use 52 MB at r0, 259 MB at r7) and on f69 (1,156 MB after r1's reach, +410 MB a round, 4 GiB at r7: OOM at 2,149 s;
the .NET build's live heap on f69 falls at each round, 136-340 MB). Before S2 the same (a3f2565b: 59 to 529 MB on hello). MEMSTATS
at the end of hello (MsRefs): all eight IlCompiler objects are members of ONE arena (identical record words, 290 outside
references in all; seven with count -2: no outside reference). Rounds merge into one arena through the objects they carry over
(`_dispatchDefs`, `_impl`, RoundFacts.Previous and what Close() keeps of the old round's dictionaries, the import cache, the pure
calls' memo) and because the group analysis puts nearly all of the compiler's types in one component. Switching off the three
switchable shares (IL2WASM_NO_SHARED_IMPL, NO_IMPORT_CACHE, NO_SHARED_PURE) changes nothing; clearing the old round's function
tables at Advance (an experiment, not landed) changes the heap 259 to 251 MB. The drop check (S2) on the round's solver closure
(`Solver+<>c__DisplayClass49_0`) walks 70,173 to 109,222 members and fails each time with 8,693 to 17,429 references from outside
the walked set and 5 to 7 held members (PlanContext: 2,034 to 3,358 walked, 720 to 1,276 outside). Classification: (b), one
large cycle group; not a counted leak (every holder found is a member of the same arena), not fragmentation (small blocks
held free 34 MB of 2.9 GB at the OOM). The type histogram at the f69 OOM (31.2 M objects, 15.9 M members, 970 k arenas):
Wasm.Instr[] 142 k arrays 800 MB, Ir.Node 2.87 M 336 MB, Node[] 2.56 M 175 MB, List<Node> 1.3 M, List<Block> 1.26 M, strings
594 k 95 MB. MEMSTATS' heap walk (tools/selfhost-memstats.sh, IL2WASM_MEMSTATS=1) printed at each doubling of the memory
works in threaded builds since the Defer fix; its end report names the holders of every IlCompiler (MsRefs) and each drop
check that walked 2,000 members or more (MsDropNote).

**Size of the self-hosted module.** 13.79 MB at 456b8a70, 13.99 MB at 77c2b0df (preinit merge), 13.5 MB at cd7e24ad, 17.3 MB at
the branch tip's own build and 20.1-20.3 MB at de794b2d / tip + main (code 10.9 MB and data 2.1 MB at 456b8a70: tools/selfhost-size.sh,
tools/wasm-sections.mjs); the commits between 77c2b0df and de794b2d are not bisected yet.

## Round 4 (2026-11-30, 12-01): why the rounds and the type system share a group, and what each edge would take

Setup: tools/groups-path.sh with ROUNDS=2 on the self-compile (the .NET build of il2wasm compiling itself), IL2WASM_GROUPS_MINCUT=1
(Groups.cs: the fewest edges of the type graph, by max flow with one unit per edge, whose removal leaves no path from the
type-system types, `EcmaType`, `EcmaMethod`, `EcmaModule`, `FieldDesc`, `EcmaField`, to the round's, `IlCompiler`, `Ir.Body`, `Analyzer`,
`ProgramSolution`; sides by exact type name, not by substring, since a `Func<FieldDesc,...>` is a round-side lambda). A cycle through both
sides needs a path each way, so the smaller direction is what splits them.

**The numbers.** One cycle-capable component of 7,766 types (round 0) and 10,201 (round 1) at cd7e24ad's analysis; 8,069 / 10,571 at the
tip. The minimum cut type-system to round is 4 edges in round 0 and 5 in round 1 (round to type-system: 40 and 41). It does not
move with the type sets' cap (64, 256 and 1,000,000 give identical components and the same probe path), nor with removing the
type sets' unknown values (a root-Top report: 37,447 of 151,250 variables unknown in round 1, and removing the largest roots does
not shrink the count, since the same variables are reached by several roots; value-source narrowing of reflection and boxing
intrinsics is past the cap anyway), nor with tracking address-taken frame locals (IL2WASM_LOCAL_KEYS=1: 37,788 unknown, same
component). The component is held by structure: shared long-lived objects both sides hold.

**The remaining cut edges (round 1), each with the proof it would need:**
1. `EcmaAssembly -> EcmaModule::_peReader` (an unproven store in `EcmaModule..ctor`) and the set that makes `PEReader` reachable from the
   modules: the reader is made once per module, in a loop, stored by the module's constructor. Needs: every `PEReader`, `MetadataReader`
   and `EcmaModule` is stored into a collection held by an immortal root's init-only field (`IlContext`'s `Dictionary<string,EcmaModule>`)
   that is only added to. Two pieces: no Remove or Clear on that exact instantiation or its interface slots (a scan of the summaries' calls
   and slots: cheap, not built) and a flow proof from each factory's result to the Add (not built; the solve has no receiver-sensitive
   flow for it).
2. `EcmaModule+EcmaObjectLookupWrapper -> ::_obj` (an unproven store in the wrapper's constructor, an `object` field): the type sets
   give the field's values as the cone of `object`; needs the wrapper's `_obj` values from its callers (handles of the module's own
   metadata).
3. `set -> IlContext` and `set -> MetadataReader`: pass-through sets of fields typed `IlContext` / `MetadataReader` in 18 round-side
   holders (`Importer._ctx`, `IlCompiler._ctx`, ...) and in the type system. These are real: both sides hold the one `IlContext`. The
   fix is the immortal root below, or nothing.
4. The dependent-handle hub (`ConditionalWeakTable` values held for their key): keys are type-system objects (`MethodDesc`), values
   are round state (`Analyzer`, `Inline+State`, `InitStores+Memo`, `ProgramBorrows`, ...). Real data flow again: a key keeps its
   value alive. It would need the values to be dropped by the round (a Remove at Close) or the table to be per round.

**What was done and is sound behind switches** (all gated: cycles 52/0, IL default/naive/verify/checked 386-388 passed with only the
f154/f155 generation tests failing intermittently, which also pass alone):
- the delegate model (per-type target and list hubs, exact `D[]` lists, `IL2WASM_NO_DELEGATE_MODEL`, `_TARGET`, `_LISTS`), with the c205
  fix: `D[]` types are requested whenever `Delegate.NewList` exists (an inlined NewList left the last round without them and the lists
  were plain `Delegate[]` the groups did not model), and stores into `Delegate._target`/`_list` are sites of the per-type hubs;
- ref-field address sets (`IL2WASM_NO_REF_FIELDS=1`), the reflection/boxing `Borrow<object>` rules (`IL2WASM_NO_REFLECT_RULES=1`);
- immortal roots (Memory/Immortals.cs, `IL2WASM_IMMORTAL_ROOTS=0` off): the entry method's one object of a type nothing else makes,
  live to the entry's returns by the planner's liveness, plus objects its constructor stores once in init-only fields; the type leaves
  the cycle search and the object is never freed. `c219_immortal_context` shows it; on the self-compile `IlContext` is rejected: the
  Cli's error path calls `Console.Error.WriteLine` after the last use of the compiler (and so of the context), where .NET could free it
  (the owner ruled strict liveness stands).

**Conclusion.** The rounds and the type system share one group because they hold the same few long-lived objects. Three of the five
cut edges need `IlContext` and its readers to be provably held to the end, which strict liveness refuses on the Cli's error path; the
other two need flow proofs the solve does not have. The group is a known limit of the analysis today; the memory growth it causes is
the round leak above.

## Round 5 (2026-12-01): the groups of the self-compile, what is left and why

**Landed on claude/selfhost-leak-1 (gated):** the constructor-arity fix in the type flow (GetConstructor(Type[]) asks for the
constructors of the array's parameter count: 111,667 methods reached in two rounds became 83,245, generated functions 10,236 to 2,626; the
self-hosted module 25.5 MB to 19.6 MB, its build 638 s to 396 s, peak 5.6 GB), one dependent hub per ConditionalWeakTable instantiation
(the one cycle component of 8,069/10,571 types became 57/353 components, the largest about 6,000 types), and an init-only delegate field's
hub holding the targets of the delegates its stores make in place (PreinitManager._impl no longer reaches IlCompiler).

**Diagnostics (IL2WASM_GROUPS_MINCUT, IL2WASM_GROUPS_LASTHOPS, IL2WASM_SITE_GROUPS_REPORT with IL2WASM_SITE_TOKENS_TRACE):** the minimum edge
cut between the type system's types and the round's is 3 edges in both rounds: IlContext (held by 16-18 round-side fields),
MetadataReader and EcmaModule._peReader. The distinct last hubs of paths from the type system to Ir.Body: round 0 has 201 (153 are per-delegate
type target hubs reached through the plain Delegate[] of round 0, whose D[] types do not exist yet), round 1 has 18: object-typed library fields
(Task.m_stateObject, Task<object>.m_result, Delegate._target), arrays of structs with object members (Dictionary entries, KeyValuePair<string,
object>[], Instr[]), struct fields (async state machine boxes), class fields (Exception._innerException, ExceptionDispatchInfo._exception, Node.X)
and PreinitManager._impl.

**Allocation-site graph (IL2WASM_SITE_GROUPS=1, branch claude/site-groups-1, site slots only for imprecise keys: IL2WASM_SITE_HEAP=N):** 59,303
tokens in round 0 and 65,530 in round 1, 27,464 and 30,214 components, one giant one of 37,446 and 41,111 tokens. 77 store sites become plain
by their sites (of about 10,000 capable ones); cost: none measurable (5.1 and 5.7 s a token solve, peak 8.77 GB). All-keys site slots, as the
prototype's, run out of memory (OutOfMemoryException at 470 s, 7.86 GB). Of the 673 type-system tokens in the giant component of round 1, 572 are
real site tokens, 360 of them entered through a site's own slot.

**The edges back (type-system token to round-side token, inside the giant component): 2,765 over 18 slots.** 2,226 are Exception._innerException
(shared slot; the round-side token is IlCompiler+GenerationsSeen, an exception the compiler throws to restart a round), 432 are the elements of
MethodDesc[] (the round-side token is ReflectionThunk, a MethodDesc subclass the compiler makes), about 105 are sixteen MethodDesc- or object-typed
fields (MethodImplRecord.Decl, UnificationGroup.DefiningMethod, InstantiatedMethod._methodDef, MethodForInstantiatedType._typicalMethodDef,
EcmaObjectLookupWrapper._obj, GetVirtualMethods's <>2__current, LockFreeReaderHashtable._entryInProcessOfWritingSentinel), and 3 are the real edge
IlContext.PreinitState -> PreinitManager (the context holds a manager made by IlCompiler.get_PreMgr()). None goes through a library container's insert:
object-sensitive cloning of containers would not touch them.

**Why they are there.** IL2WASM_TYPESETS_WHYTOP names the store that made Exception._innerException unknown: the store in Exception..ctor,
whose parameter is the union of every caller of every exception constructor and whose `this` is every exception type (a constructor body is
analysed once, not per subclass). The 16 small fields are the same pattern (a base constructor's store). Elem(MethodDesc) is the static cone of
MethodDesc, which includes ReflectionThunk; WHYTOP found no store that made it unknown.

**What would fix them, and why it was not done.**
1. Exception flow (a caught exception is the union of what the try body can throw): useless in this lattice. A type set is capped at 64 types, and
   the runtime raises framework exceptions without a visible throw (null reference, bounds, cast, overflow, helper functions lowering inserts), which
   are over a hundred types, so the set is Top again; and GenerationsSeen is thrown and caught by catch (Exception), so a sound model keeps it in the
   shared field.
2. Constructor contexts: a base constructor that stores parameters into fields analysed once per exact type at the root of the chain, so a
   type-system exception's inner holds only what its own constructors were given (per-(method, context) variables and method states in the
   solver: its core, about 2 to 3 days, the payoff uncertain with the real PreinitState edge and Elem(MethodDesc) still there).
3. Option 1 in docs: delegate creation-site tokens in the type sets (the general form of the delegate-field rule above).
4. Immortal roots for IlContext, MetadataReader and PEReader (Memory/Immortals.cs): refused by strict liveness on the Cli's error path.

**Conclusion.** The self-compile's rounds and the type system still share one group, by 18 slots whose cause is constructor and cone
imprecision in the type solve, plus one real edge. The gains above are landed; the rest is a known limit documented here.

**Constructor contexts (claude/selfhost-leak-2, IL2WASM_NO_CTOR_INIT=1 off).** A field that only constructors store, each by one store of one of its
own parameters (this.f = p), is split by the holder's exact type: a `newobj C(args)` writes the argument sets under C's key (field, C), a base
constructor call `base..ctor(this, args)` writes them under each exact type of the receiver (the wild key when the receiver is unknown), a read
through a receiver reads the keys of the receiver's exact types, and the groups graph has a hub for each (field, holder type)
(TypeSets.InitPatternField, CtorInits, WriteCtorInits; Groups.cs). Examples: Exception._innerException, AggregateException._innerExceptions.
Eligibility: every store of the field is such a constructor store, none takes its address, reflection cannot set fields, the field is not a
struct, array or value type. Self-compile, two rounds: the largest cycle component 6,166 to 5,594 types (round 0) and 6,026 to 5,146 types (round 1),
the types in capable components 6,932 to 6,176 (round 1), 179 s to 182 s and 9.41 GB to 9.57 GB peak. The min cut stays 3 edges (IlContext,
MetadataReader, EcmaModule._peReader) and the number of distinct last hubs stays 18 in round 1, with another mix.

**The long tail, with an estimate for each rule (hours of work, a gate each).** The 18 last hubs of round 1 after the constructor contexts:
1. Task.m_stateObject and Task<object>.m_result (fields of Task, set by constructors and by methods: the pattern rule does not cover a store from a
   method; needs a rule for a field set by a constructor and by Task's own methods, per holder type): 4 to 8 hours.
2. Delegate._target through Delegate.WithList (a store into a delegate just made, from another delegate's target; the per-delegate-type hubs know
   the type, the target set of the type is the union of all its creation sites): 2 to 4 hours with the init-only delegate-field rule extended to WithList.
3. Dictionary entry arrays (Dictionary<FieldDesc,object>, <object,native int>, <string,object>, <MethodDesc,Body>), KeyValuePair<string,object>[],
   DiagNode.Value, Instr[]: arrays of structs holding references, stored through addresses: the key is per instantiation, the imprecision is that every
   dictionary of an instantiation shares it; needs allocation-site tokens (option 1) for the arrays or an object-sensitive clone of the container's
   insert: 1.5 to 3 days.
4. Async state machine boxes (AsyncStateMachineBox<..>.StateMachine, a struct stored through an address): 4 to 8 hours for a rule that treats a box's
   struct field as its owner's.
5. ExceptionDispatchInfo._exception, ConcurrentDictionary.Node._value (a class field set by a constructor from a parameter, plus other stores): the
   constructor-context rule with a second store pattern: 2 to 4 hours each.
6. HttpHeaders.HeaderStoreItemInfo.ParsedAndInvalidValues (an object field, a store through an address): 2 to 4 hours.
7. Elem(MethodDesc) (the static cone of MethodDesc, whose subclass ReflectionThunk is the compiler's own): WHYTOP printed nothing for it; the source
   is not found; 2 to 4 hours more to find it.
8. The real edge IlContext.PreinitState -> PreinitManager and the three shared objects (IlContext, MetadataReader, EcmaModule._peReader): these
   need them provably held to the end of Main (immortal roots, refused by strict liveness on the Cli's error path) or no change.
None of these separates the two sides alone (the min cut is the shared objects); together they are about 3 to 5 days, and the group stays for the
three shared objects whatever is done. The decision of 2026-12-01: stop here, land the gains, keep this list to resume.
