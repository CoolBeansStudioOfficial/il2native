# FunctionLowering -> IlCompiler (`C.*`) access inventory

Scope: the 90 members in members.txt, as used from FunctionLowering*.cs, Filters.cs, CanonicalLookups.cs, ConstDivide.cs.
Paths are relative to src/Il2Wasm/IL/. "Mod" means `C.Module` (WasmModule: Functions, Globals, Table, InlineScopes).
Classes: A = symbol, created on first request (creation order changes the output); B = note; C = read-only;
C* = read with a lazy memo or cache written on read; D = emit/other.

## Table

| member | defined | class | reason (what it writes / memo) |
|---|---|---|---|
| ArenaLinkFn | Lower/Groups.cs:54 | A | `ArenaRt` -> FunctionFor(CoreMethod(Rt.ArenaLink)) |
| ArenaLinkFreshFn | Lower/Groups.cs:74 | A | same as above (ArenaLinkFresh) |
| ArenaPinElementsFn | Lower/Groups.cs:69 | A | same (ArenaPinElements) |
| ArenaPinFn | Lower/Groups.cs:65 | A | same (ArenaPin) |
| ArenaUnlinkFn | Lower/Groups.cs:64 | A | same (ArenaUnlink) |
| ArenaUnlinkFreshFn | Lower/Groups.cs:75 | A | same (ArenaUnlinkFresh) |
| Boxed | Lower/FieldPlans.cs:27 | B | Constructed(t) (TypeId, _constructedOrder); `_boxedValues.Add`; if `_fieldPlansWanted`, PlanOf -> `_plans` and DataBlob into `_blobs`. Order matters |
| CanonCtxGlobal | Lower/CanonicalSpecs.cs:39 | A | first call does `Module.Globals.Add(CanonCtx)` (`_canonCtxAdded` flag), so the global's index depends on order |
| CastFn | Lower/IlCompiler.cs:1073 | A | `_cast` dict + Mod.AddFunction "rt.cast T"; body calls IsInstFn, StringLiteral, FunctionFor |
| CctorCheck | Lower/Statics.cs:26 | A | also emits into caller's `e`. Writes `_cctorTypes`, `_init` + Mod.AddFunction "static init T", EmitInit (InitFlag/NamedStatic static blocks, `_cctorFailed/_cctorCheck` ??=, StringLiteral, FunctionFor, EhPush/EhPop); Preinit(t) (`_preInfo` memo, RegisterPreinit), PreinitCountTrigger |
| CctorCheckForCall | Lower/Statics.cs:43 | A | calls CctorCheck (above) |
| CheckLive | Lower/Checks.cs:33 | A | `_checkLive` lazy + Mod.AddFunction "rt.check_live" |
| CheckLiveOn | Lower/Checks.cs:32 | C | `_checked && s_checkLive` (static readonly). Set before lowering |
| ClearLinkedFn | Lower/Groups.cs:348 | A | LinkedStructFn: `_linkedStructFns` + Mod.AddFunction |
| Constructed | Lower/IlCompiler.cs:906 | B | TypeId(t); `Needs.Type` (already locked, Need.cs:18); `_constructed`/`_constructedOrder`/`_whyConstructed[t]=_compiling`; recursive for value-element arrays. Order changes type ids and the constructed order |
| Context | Lower/IlCompiler.cs:128 | C | returns `_ctx`. Uses: `GetWellKnownType`, `SystemModule` (the type system has internal caches of its own: not checked, see note) |
| CopyAssignFn | Lower/Groups.cs:346 | A | LinkedStructFn (as ClearLinkedFn) |
| CoreFn | Lower/Threads.cs:137 | A | FunctionFor(CoreMethod(..)) |
| CoreMethod | Lower/IlCompiler.cs:130 | C* | a type-system lookup, but `Facts.MarkIndirect(r)` writes `ProgramFacts._indirect` and calls `OnChange` (the Worklist's Signal/Requeue if it is still hooked; I could not tell whether it is hooked during lowering) |
| DelegateInvoke | Lower/Runtime2.cs:954 | A | `_invokes` + Mod.AddFunction "delegate invoke"; Rt.NonNull |
| DelegateNullThis | Lower/Runtime2.cs:1046 | A | `_delegateNullThis` lazy + AddFunction; Constructed, TypeId, StringLiteral, FunctionFor |
| DelegateTargetFn | Lower/Runtime2.cs:994 | A | `_thunks` + AddFunction "delegate thunk", DispatchFor, `_delegateVirtual`, `_delegateFnMethods.TryAdd`, CctorCheckForCall, CanonCtxGlobal, FunctionFor |
| DispatchFor | Lower/IlCompiler.cs:925 | A | `_stubs` + AddFunction "dispatch slot"; `_whyStub[slot]=_compiling` |
| EhDecide | Lower/Filters.cs:41 | A | `_ehDecide ??= Mod.AddFunction` |
| EhPop | Lower/Filters.cs:39 | A | `??=` AddFunction |
| EhPush | Lower/Filters.cs:38 | A | `??=` AddFunction |
| EhRestore | Lower/Filters.cs:47 | A | `??=` AddFunction |
| EhSaveClause | Lower/Filters.cs:46 | A | `??=` AddFunction |
| EhSaveRecord | Lower/Filters.cs:45 | A | `??=` AddFunction |
| EmitStaticAddr | Lower/Threads.cs:169 | A | also emits into caller's `e`. StaticAddress (below); threads: IsIntrinsicStatic (`_intrinsicStatic` memo), `_tlsIntrinsicAt`/`_tlsBlocks`, TlsBlockFor, `_tlsFieldSet/_tlsFields`, TlsBaseGlobal (lazy `Module.Globals.Add`) |
| ExceptionTag | Lower/IlCompiler.cs:31 | C | readonly, added to Mod in the ctor (IlCompiler.cs:113) |
| Facts | Lower/IlCompiler.cs:28 | C* | used only as `C.Facts.Substitutions.Method(m)` (SelfTest.cs:70). Reach/Substitutions.cs:70 lazily `Load`s the module's XML into `_loaded`/`_methods` |
| FieldData | Lower/Runtime2.cs:73 | A | `_rva` memo + DataBlob -> `_blobs.Add` (data-segment order) |
| FirstPass | Lower/Filters.cs:40 | A | `??=` AddFunction |
| FunctionFor | Lower/IlCompiler.cs:633 | A | `_functions`, Mod.AddFunction/AddImport, `_queue.Enqueue`, `_why`, `_whyDispatch`, `_whyGen`, `_countInner`, SetFrame; MarkIndirect. Reads the single field **`_compiling`** (IsDirectCallee) and `_dispatchWhy`/`_countWrapping`/`_lateClosed`; static `s_fnTrace` read-only |
| Groups | Lower/Groups.cs:42 | C* | `_groups ??= MakeGroups()` (TryCoreMethod -> MarkIndirect). Sub-members used: see below |
| GuardFallback | Lower/IlCompiler.cs:941 | A | `_guardFallbacks` + DispatchFor + AddFunction "guard fallback" |
| InlineScopeOf | Lower/DebugInfo.cs:103 | A | `_inlineScopes`, `_frameHolders` memos; **`Module.InlineScope(...)`** appends to Mod (WasmModule.cs:184); PositionOf |
| IsInstFn | Lower/IlCompiler.cs:1062 | A | `_isinst` + AddFunction "rt.isinst"; Reflectable/TypeId when CanonActive |
| LinkAtFn | Lower/Groups.cs:87 | A | `_linkAt` lazy AddFunction "arena.link at" + ArenaRt |
| LinkSite | Lower/Groups.cs:58 | A | `_linkSites.Add`; the returned count is emitted as an i32 constant (only with Constants.MemStats), so the number depends on order |
| LinkSiteFn | Lower/Groups.cs:59 | A | ArenaRt("LinkSite") |
| LinksLeaves | Lower/Groups.cs:335 | C* | `_linksLeaves[st]` memo; reads Groups.AddressStoreMayLink (a memo too) |
| LoadRetainFn | Lower/Threads.cs:440 | A | `_loadRetain` lazy AddFunction; Groups, TryCoreMethod, CoreFn |
| LoweringPos | Lower/Diagnostics.cs:70 | B | lowering **writes** `C.LoweringPos = E.CurrentPos` (FunctionLowering.cs:389); Locate reads it for warnings (diagnostic text only). One field shared by all threads: must be per thread |
| MdArrayCtor | Lower/MdArrays.cs:25 | A | `_mdCtors` + Constructed + AddFunction "rt.md_new"; FunctionFor |
| Module | Lower/IlCompiler.cs:29 | A | direct: `C.Module.AddFunction("filter ...")` (Filters.cs:214); `E.I32Fn(C.Module, f)` -> `Module.TableSlot` appends to `Table` and sets `f.TableIndex` (FunctionLowering.cs:846, 852, 1739; CanonicalLookups.cs:265) |
| NewEhSite | Lower/Filters.cs:62 | A | `_ehSites.Add` and the index is returned into code; sets `_anyFilter` |
| NoteBlockingWait | Lower/Diagnostics.cs:133 | B | Report -> `Diagnostics.Add` (order of messages only). Locate -> PositionOf can grow `_files/_positions` (debug info, see PositionOf) |
| NoteCanonStructArray | Lower/CanonicalSpecs.cs:498 | B | `_canonStructArrays.Add`; Constructed + Reflectable (type ids). Order matters |
| NoteDynThreadStatics | Lower/CanonicalSpecs.cs:50 | B | first call: FunctionFor(DynTypes.ReleaseThreadBlocks) + `ReleaseDynBlockFn ??=` AddFunction, so it creates functions and order matters |
| NoteStableStatic | Lower/IlCompiler.cs:1170 | A | writes the caller's own `fn.StableStatics` (local), but also Preinit(owner) (`_preInfo`, RegisterPreinit) and InitFlag (`_initFlags`, `_staticBlocks`); reads `sol.WrittenOnlyByOwnCctor` (C*: `_cctorOnly`, `_reflectionSets ??=`, Solver.cs:754) |
| NoteToken | Lower/DelegateMethods.cs:39 | B | `_tokenSeen`/`_tokenMembers` list; the list order drives the record entries (TokenQueries), so order matters |
| NoteTypeOf | Lower/Activation.cs:31 | B | `_typeOfs`/`_typeOfOrder`; order matters |
| OnCatchFn | Lower/DebugInfo.cs:188 | A | `_onCatch ??=` FunctionFor(Rt.OnCatch) or AddFunction |
| PartAttachFn | Lower/Parts.cs:40 | A | PartRt -> FunctionFor(CoreMethod) |
| PartDetachFn | Lower/Parts.cs:41 | A | same |
| PartListSlotAttachFn | Lower/Parts.cs:37 | A | same |
| PartListSlotDetachFn | Lower/Parts.cs:38 | A | same |
| PartRt | Lower/Parts.cs:39 | A | FunctionFor(CoreMethod(Rt.name)) |
| Parts | Lower/Parts.cs:32 | C* | `Groups.AnyParts`, through the lazy Groups |
| PinsStatic | Lower/Groups.cs:79 | C* | Groups.Any + AddressStoreMayLink (memo `_addr`) |
| PinsStaticElements | Lower/Groups.cs:67 | C* | same |
| PositionOf | Lower/DebugInfo.cs:65 | A | `_seqPoints` memo; appends to `_files`/`_fileIndex`/`_positions`/`_posIndex` (the line table's indices, so the order changes debug output); PdbOf |
| RcStats | Lower/IlCompiler.cs:484 | B | (IL2WASM rcstats mode only) `s.Count` retags the caller's own body and writes `_tags/_lastTagged/_pending` under `lock(_tags)`; `Emitter.CauseOf` is a **static** id table (locked), so tag numbers follow the order of calls |
| RdExpression | Lower/CanonicalSpecs.cs:227 | A | `_rdBlobs` memo, DataBlob, `_rdPendingBlobs`, TypeId, Reflectable, NoteSpecDef |
| Reflectable | Lower/Runtime2.cs:482 | B | TypeId + `_reflectable/_reflectableOrder`; order matters |
| ReleaseField | Lower/Parts.cs:48 | D | emits into caller's `e`; but also PartListSlotDetachFn/PartDetachFn (A), ReleaseOfHeldField -> ReleasePlain (A) and `ThreadEscape.MayShareField` (C*) |
| ReleasePlain | Lower/Threads.cs:998 | A | `??=` AddFunction |
| RetainPlain | Lower/Threads.cs:997 | A | `??=` AddFunction |
| Rt | Lower/IlCompiler.cs:30 | C | readonly RtFns (made in the ctor). Its members are all A, see below |
| SharesSlot | Lower/Threads.cs:1012 | C* | `Solution.ThreadEscape` (`??=`), `Threaded` (`??=`); MayShareField/Elements -> `FieldHolds`/`ElementsHold` -> TypeSets.HoldsSet -> **VarId adds to `st.Ids/st.Vars`** and AliasesOf writes `_aliasesOf` (TypeSets.cs:134, 383, 413) |
| SharesType | Lower/Threads.cs:1009 | C* | ThreadEscape `??=`, Threaded `??=`; MayShare is a pure read |
| Solution | Lower/IlCompiler.cs:492 | C | the field itself is fixed. Sub-members: see below (some are C*) |
| StackPointer | Lower/IlCompiler.cs:32 | C | readonly global, added in the ctor |
| StaticAddress | Lower/IlCompiler.cs:1148 | A | `_staticAddrs` memo; StaticBlock -> `_staticBlockAt/_staticBlocks`, NoteStaticOwner, NotePreinitBlock; FieldData for RVA |
| StoreRefFn | Lower/Threads.cs:485 | A | `_storeRef` lazy AddFunction |
| StringLiteral | Lower/IlCompiler.cs:1209 | A | `_literals/_literalOrder` (`_literalWhy` uses `_compiling`) |
| StructLoadLockedFn | Lower/Threads.cs:510 | A | StructLockedFn: `_structLocked` + AddFunction |
| StructStoreLockedFn | Lower/Threads.cs:507 | A | same |
| ThrowHook | Lower/Filters.cs:49 | A | `_throwHook` lazy AddFunction + FunctionFor(Rt.OnThrow) |
| ThrowNew | Lower/Runtime2.cs:1063 | A | `_throwNew` + AddFunction; Constructed, TypeId, FunctionFor |
| TokenAddress | Lower/DelegateMethods.cs:43 | C | only called inside a `LateAddr` closure (FunctionLowering.cs:823), so it runs at layout time after lowering and reads `_fieldEntryOf/_entryOf/_ctorEntryOf` (MemberRecords.cs) |
| TraceImport | Lower/Runtime2.cs:45 | A | `_trace ??= Module.AddImport` |
| TryIntrinsic | Lower/IlCompiler.cs:1242 | D | emits into the caller's emitter and calls `fl.PushArgs/SetResult`, but is A-heavy: Constructed, TypeId, FunctionFor, IsInstFn, NamedStatic, many `??=` fns (ResourceInitFn, DelegateMethodFn, ArrayFn, PartUOffFn, LinkAtFn...), TryGroupIntrinsic/TryThreadIntrinsic/TryUpstreamIntrinsic; sets flags `_assembliesWanted, _resourcesWanted, _fieldPlansWanted` (+PlanOf loop), `_delegateMethodUsed, _objectArrayUsed, _dynamicUsed, _boxesElements` |
| TypeId | Lower/IlCompiler.cs:896 | A | `_typeIds/_types` (ids in order of first request) |
| UnboxFn | Lower/IlCompiler.cs:1088 | A | `_unbox/_unboxExact` + AddFunction; UnboxTestFn, IsInstFn, StringLiteral, FunctionFor |
| UnlinkAtFn | Lower/Groups.cs:102 | A | `_unlinkAt` lazy AddFunction |
| UpStoreFn | Lower/Parts.cs:42 | A | PartRt |
| VariantFor | Lower/IlCompiler.cs:710 | A | `_variantFns/_variantOf`, AddFunction, `_queue`, `_why`; MarkIndirect; reads `_compiling` |

### Sub-members used through objects
- **`C.Rt.*`** (RtFns, Lower/IlCompiler.cs:1994): AllocObject, AllocArray (FunctionFor); NonNull, Retain, Release (lazy fields
  + `M.AddFunction`; Retain/Release also WatchEvent -> `Module.Globals.Add`, CheckedCount, `c.Parts`); ElemAddr, Checked, ConvOvf,
  ConvSaturateSmall, FRem, Range, RetainStruct, ReleaseStruct (`Cached`: `_cache` dict + AddFunction, :2072). **All A.**
- **`C.Groups.*`** (GroupFactsAdapter, Memory/Groups.cs:2894, or SimpleGroups/NoGroups, Memory/StoreKinds.cs): Any,
  IsListUp, IsPartListMethod, PartListOfSlot, SlotOfUp, UpOfSlot: C (reads of GroupFacts sets). AddressStoreMayLink: **C*** (`_addr`
  / SimpleGroups `_addrLinks` memo). KindOf: **C*** (adapter's ArrayMayLink `_arrays` memo; GroupFacts.KindOf `Late++`, a counter
  with no lock, Memory/Groups.cs:182).
- **`C.Solution` (ProgramSolution)**: Threaded: **C*** (`_threaded ??=`, Solver.cs:999). ThreadEscape: **C*** (`??= new ThreadEscape`,
  Memory/Threads.cs:698; the ctor does the whole Solve). Covers, ExactTypes, AddrRetKeys, AddrParamKeys: C (TryGetValue only).
  IsImmortalType: **C*** (lazy `ImmortalTypes` -> `_immortalTypes`, Immortals.cs:31). ThreadEscape.WorkerStatic, MayShareNode, MayShare,
  DescribeShared (trace only): C. ThreadEscape.KeyMayBeShared: **C*** (`_workerStaticDefs ??=`). ThreadEscape.ImmortalEmptyStatic:
  **C*** (`_emptyArrayStatic` memo; can call `sol.BodyOf(m)`, which may **re-import** a body: Importer.Import, Solver.cs:282).
  Through SharesSlot/ReleaseField: MayShareField, MayShareElements: **C*** (VarId/AliasesOf writes, above).
- **`C.Facts.Substitutions.Method`**: C* (lazy Load). **`C.Context`**: GetWellKnownType, SystemModule.

## Summary

Counts (90): **A 62**, **B 10** (Boxed, Constructed, LoweringPos, NoteBlockingWait, NoteCanonStructArray,
NoteDynThreadStatics, NoteToken, NoteTypeOf, RcStats, Reflectable), **C 7** (CheckLiveOn, Context, ExceptionTag, Rt,
Solution, StackPointer, TokenAddress), **C* 9** (CoreMethod, Facts, Groups, LinksLeaves, Parts, PinsStatic,
PinsStaticElements, SharesSlot, SharesType), **D 2** (ReleaseField, TryIntrinsic; both also do A work).
For every B except LoweringPos, NoteBlockingWait and RcStats, the order of recording reaches the module: through type ids,
constructed or reflectable order, or the order of the record entries. NoteBlockingWait changes only the order of diagnostics
(plus the position-table growth in PositionOf). LoweringPos is a shared scratch field. RcStats only matters in its measuring mode.

**C* memos (need a lock or a precompute before parallel lowering):**
- IlCompiler: `_groups ??=` (Groups), `_linksLeaves` (LinksLeaves). Also, reached from A members: `_preInfo` (Preinit),
  `_intrinsicStatic`, `_seqPoints`, `_inlineScopes`/`_frameHolders`, `_staticAddrs`, `_rdBlobs`, `_rva`.
- Facts: `ProgramFacts._indirect` + `OnChange` (from CoreMethod/FunctionFor/VariantFor/TryCoreMethod); `Substitutions._loaded/_methods`.
- IGroupFacts: `GroupFactsAdapter._addr`, `_arrays`; `SimpleGroups._addrLinks`; `GroupFacts.Late++`.
- ProgramSolution: `_threaded ??=`, `_threadEscape ??=`, `_immortalTypes`, `_cctorOnly` + `_reflectionSets ??=`
  (WrittenOnlyByOwnCctor), TypeSets `st.Ids/st.Vars` (VarId) and `_aliasesOf` (HoldsSet via FieldHolds/ElementsHold).
- ThreadEscape: `_workerStaticDefs ??=`, `_emptyArrayStatic` (+ BodyOf may re-import).
- Easy precompute: touch Groups, Solution.Threaded, Solution.ThreadEscape and ImmortalTypes once before the parallel phase.
  The per-key memos (`_addr`, `_linksLeaves`, `_emptyArrayStatic`, `_cctorOnly`, VarId/AliasesOf) need locks or concurrent maps.

**Writes to `C.Module` directly from lowering:** `C.Module.AddFunction` (Filters.cs:214, the filter function);
`Module.TableSlot` through `E.I32Fn(C.Module, ...)` (FunctionLowering.cs:846, 852, 1739; CanonicalLookups.cs:265), which
appends to `Table` and fixes `TableIndex` in order. Indirectly through C members: AddFunction (almost every A), AddImport
(FunctionFor imports, TraceImport), `Globals.Add` (CanonCtxGlobal, TlsBaseGlobal, ThreadIdGlobal, WatchEvent, EhGlobal),
`InlineScope` (InlineScopeOf).

**Other shared or static state found:**
- `IlCompiler._compiling` is a single field that FunctionFor, VariantFor, DispatchFor, Constructed and StringLiteral read
  (MarkIndirect decision, `_why*`). It is set in CompileMethodCore (IlCompiler.cs:817). It must become per thread or be passed in.
- `[ThreadStatic]` statics that lowering touches: `IlCompiler.NoteFatSig/FatSigPossible` (`s_fatSigs`), `NoteRdOwner`
  (`s_rdOwners`), `s_staticOwners`, `s_canonKnown` (CanonicalSpecs.cs:65-83). Called as static members from FunctionLowering.
  On a worker thread these sets would be empty or separate: **a silent correctness hazard**. Also thread-static:
  `HashSeq.t_next` (Ir.cs:51), `Inline.PreinitedType`, `Emitter.CauseOverride`, `FrameSlots.StackPointer`, `Locals.MayThrow/Threads`
  (back end, not checked further).
- Static, locked: `FunctionLowering` stats (`s_variants` etc., Plan.cs:123, under `lock(s_variants)`), `Emitter.CauseOf`
  ids. Static, not locked: `IlCompiler.ImplCalls/ImplHits/ImplNull` counters (dispatch resolution; I did not see them reached
  from these members). `FunctionLowering.Observer` is a static hook.
- `Ir.Constants.Threads` (= `IlCompiler.ThreadBuild`) is a plain static bool, only read during lowering.
- Not verified: the Internal.TypeSystem lazy caches (CanCastTo, GetMethods, field layout, instantiation) are hit everywhere,
  and so are the DispatchIndex caches (already locked, DispatchIndex.cs:30-48). Not checked: the bodies of `Sig`, `PdbOf`,
  `RegisterPreinit`, `NoteSpecDef`, `TryUpstreamIntrinsic`/`TryThreadIntrinsic` beyond what is listed above.
