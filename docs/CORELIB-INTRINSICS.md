# CoreLib intrinsics: what the compiler implements

Part of docs/CORELIB.md. The core library (src/Il2Wasm/Upstream/System.Private.CoreLib) declares some methods with no
IL body, and the compiler lowers each call by name. This file lists them. The code is the authority: the lowering is
`IlCompiler.TryIntrinsic` (src/Il2Wasm/IL/Lower/IlCompiler.cs, with the cycle groups' cases in `TryGroupIntrinsic`,
Groups.cs, and the thread cases in Threads.cs), `IlCompiler.TryUpstreamIntrinsic` (Runtime2.cs) and Activation.cs
(`RuntimeType.CreateInstanceOfT` and friends), and the memory model's contract for each one is the hand table
`Memory/IntrinsicSignatures.cs` (what it writes, whether it releases, whether it returns). A method that is marked
but missing from that table counts as writing anything and running anything, which is sound and slow.

The signatures below are read from the built CoreLib (`dotnet tools/BuildCoreLib/bin/Release/net11.0/BuildCoreLib.dll
natives`, which prints them by kind). The comment above each declaration (in Boundary/, mostly Runtime.cs) says what
it is for.

## Counts

| Group | Count |
|---|---|
| `[Il2Wasm.Runtime.Intrinsic]` methods, all `extern` (section 1A) | **251** (Atomic 15, DynTypes 10, Generics 6, Il2WasmArrays 6, Mem 19, Rt 152, TextScan 4, TypeInfo 38, System.Delegate 1) |
| `[System.Runtime.CompilerServices.Intrinsic]` methods in the Mono half of CoreLib (section 1B) | **20**, all with C# bodies |
| `[Il2Wasm.Runtime.Intrinsic]` static fields (section 2) | **41** fields in 12 declarations, all in `Rt` |
| Upstream methods the compiler replaces by name (section 3) | 41 names |
| `[Import]` methods (section 4) | **64** declarations in 7 files, plus 145 generated copies |

`Il2Wasm.Runtime.IntrinsicAttribute` and `ImportAttribute` are declared in Boundary/Runtime.cs. The compiler recognizes
them by full name. The lowering never looks at the System attribute (section 1B); the analyses only treat its methods
as opaque (`Reach/ProgramFacts.Opaque`).

## Rules of the lowering

1. **The dispatch key is `ContainingType.Name + "." + Method.Name`**, not the namespace and not the overload: all
   overloads of a name share one case. The arguments are already on the wasm stack when the case runs. Refs and
   pointers are i32 addresses (wasm32), and `nint` is i32. `TypeInfo.*` has a case of its own (`TryTypeInfo`).
2. **Ownership is part of the contract.** `Rt.Take<T>(addr)` yields an owned reference to the object at an address,
   `Rt.Borrow<T>` a borrowed one that is retained. The memory model reads the effects of each intrinsic from
   `IntrinsicSignatures`, so a new intrinsic needs a row there.
3. **Compile-time switches are constants.** The `Rt.No*`, `*Break`, `*Stats`, `Checked`, `NoThreads`, `ThreadMode` and
   similar methods lower to an `i32.const` (or a generated function that returns one) from the compiler's options and
   `IL2WASM_*` environment switches. A switch that is off removes the code it guards.
4. **Whole-program values are late.** `Rt.HeapBase`, `Rt.StaticsEnd`, `Rt.TlsSize`, the type ids of `Rt.TypeIdOf` and
   the tables behind `SccOf`, `ArenaSlots`, `PartUOff` and the arena functions are known only after the program is
   lowered, so the lowering emits placeholders that are patched at the end.
5. **Some intrinsics change the whole-program analysis.** `Rt.MarkConstructed<T>`, `Rt.TypeName`, `Rt.IsInstanceOf<T>`
   and the `Activator` cases make a type constructed or request names and tables.
6. **NaN handling** (SPEC 7): `Rt.CopySign` canonicalizes its operand first (`rt.canon_f64`); `ConvertToIntegerNative`
   saturates and maps NaN to 0 on every machine. `Unsafe.As` and the `Rt.F32Bits`/`F64Bits` family are plain
   reinterpretations.
7. **Thread mode is whole-program.** In a module with threads the static fields of section 2 are thread-static (in the
   thread's block, addressed from `Rt.TlsBase`); without threads they are plain statics.

## 1. `[Il2Wasm.Runtime.Intrinsic]` methods

### 1A. Methods

All 251 are `static extern`. Generic methods are marked `<T>`; `ref int` is a `ref` parameter.

#### Atomic (15)

- `Add32` (ref int,int) -> int
- `Add64` (ref long,long) -> long
- `CompareExchange32` (ref int,int,int) -> int
- `CompareExchange64` (ref long,long,long) -> long
- `CountAdd32` (ref int,int) -> int
- `CountCompareExchange32` (ref int,int,int) -> int
- `Exchange32` (ref int,int) -> int
- `Exchange64` (ref long,long) -> long
- `Fence` () -> void
- `Load32` (ref int) -> int
- `Load64` (ref long) -> long
- `Notify` (ref int,int) -> int
- `Store32` (ref int,int) -> void
- `Store64` (ref long,long) -> void
- `Wait32` (ref int,int,long) -> int

#### DynTypes (10)

- `ExactTypeId` (object) -> int
- `Info` () -> int
- `InitEnter` (int) -> int
- `InitExit` (int) -> void
- `InitFail` (int) -> void
- `ProgramStatics` (int,int) -> int
- `ProgramThreadStatics` (int) -> int
- `ReleaseDynBlock` (int,int) -> void
- `RunCctor` (int,int) -> void
- `SetCtx` (int) -> void

#### Generics (6)

- `Implements<T>` (string) -> bool
- `IsEnum<T>` () -> bool
- `IsNullable<T>` () -> bool
- `New<T>` (string) -> object
- `New<T1,T2>` (string) -> object
- `NewOfNullableArg<T>` (string) -> object

#### Il2WasmArrays (6)

- `BoxesElements` () -> void
- `ClearElements` (Array,int,int,int) -> void
- `CopyElements` (Array,int,Array,int,int,int) -> void
- `ElementSize` (Array) -> int
- `HasCountedElements` (Array) -> bool
- `RankOf` (Array) -> int

#### Mem (19)

- `Copy` (int,int,int) -> void
- `Fill` (int,int,int) -> void
- `Grow` (int) -> int
- `LoadF32` (int) -> float
- `LoadF64` (int) -> double
- `LoadI16` (int) -> int
- `LoadI32` (int) -> int
- `LoadI64` (int) -> long
- `LoadI8` (int) -> int
- `LoadU16` (int) -> int
- `LoadU8` (int) -> int
- `RefI32` (int) -> ref int
- `Size` () -> int
- `StoreF32` (int,float) -> void
- `StoreF64` (int,double) -> void
- `StoreI32` (int,int) -> void
- `StoreI64` (int,long) -> void
- `StoreU16` (int,int) -> void
- `StoreU8` (int,int) -> void

#### Rt (152)

- `Abs` (double) -> double
- `AbsF` (float) -> float
- `AddressOf` (object) -> int
- `ArenaClearObject` (int) -> void
- `ArenaFinType` (int) -> int
- `ArenaFinalizeObject` (int) -> void
- `ArenaFreeObject` (int) -> void
- `ArenaIsSlot` (int,int) -> int
- `ArenaReport` () -> bool
- `ArenaSlots` (int) -> int
- `ArenaVisitObject` (int) -> void
- `ArrayElementSizeAt` (int) -> int
- `ArrayGrow` (int,int,int,int) -> int
- `ArrayMoveMode` () -> int
- `ArrayRankAt` (int) -> int
- `Borrow<T>` (int) -> T
- `BoxDataOffset<T>` () -> int
- `BulkEnter` () -> void
- `BulkExit` () -> void
- `CanonOn` () -> bool
- `Ceiling` (double) -> double
- `CeilingF` (float) -> float
- `ChainWalk` () -> bool
- `Checked` () -> bool
- `ContainsReferences<T>` () -> bool
- `CopySign` (double,double) -> double
- `DeadlockDump` () -> bool
- `DelegateArity` (Delegate) -> int
- `DelegateMethodEntry` (int) -> int
- `DropStats` () -> bool
- `DynamicArguments` (Delegate,object[]) -> object[]
- `DynamicInvokeRaw` (Delegate,object[]) -> object
- `F32Bits` (float) -> int
- `F32FromBits` (int) -> float
- `F64Bits` (double) -> long
- `F64FromBits` (long) -> double
- `FirstChance` (object) -> void
- `FirstChanceWanted` () -> bool
- `Floor` (double) -> double
- `FloorF` (float) -> float
- `FrameMethods` () -> int
- `FramesWanted` () -> bool
- `FusedDrop` () -> bool
- `GcStress` () -> bool
- `GenTrack` () -> bool
- `GroupLocalType` (int) -> int
- `HeapBase` () -> int
- `HoldEpoch` () -> void
- `HoldPages` () -> bool
- `I32Clz` (int) -> int
- `I32Ctz` (int) -> int
- `I32Popcnt` (int) -> int
- `I32Rotl` (int,int) -> int
- `I32Rotr` (int,int) -> int
- `I64Clz` (long) -> long
- `I64Ctz` (long) -> long
- `I64Popcnt` (long) -> long
- `I64Rotl` (long,long) -> long
- `I64Rotr` (long,long) -> long
- `IsInstanceOf<T>` (object) -> bool
- `IsReference<T>` () -> bool
- `LinkAt` (int,int) -> int
- `LinkDependent` (int,int,int) -> int
- `MarkConstructed<T>` () -> int
- `Max` (double,double) -> double
- `MaxF` (float,float) -> float
- `MemStatsOn` () -> bool
- `Min` (double,double) -> double
- `MinF` (float,float) -> float
- `MoveRefs` (int,int,int) -> bool
- `MoveStructs<T>` (int,int,int) -> bool
- `NoAdoptCheck` () -> bool
- `NoArrayReplace` () -> bool
- `NoDestroyByBits` () -> bool
- `NoDropCheck` () -> bool
- `NoDyingNote` () -> bool
- `NoDyingUp` () -> bool
- `NoEarlyGiveBack` () -> bool
- `NoFastDestroy` () -> bool
- `NoFinRevive` () -> bool
- `NoFreeList` () -> bool
- `NoFreshJoin` () -> bool
- `NoFusedJoin` () -> bool
- `NoMergeRepoint` () -> bool
- `NoNodePath` () -> bool
- `NoOwnedChain` () -> bool
- `NoPinnedSkip` () -> bool
- `NoPlainParents` () -> bool
- `NoPlainParts` () -> bool
- `NoShedHolds` () -> bool
- `NoSlotWalk` () -> bool
- `NoStoreWaits` () -> bool
- `NoTakeIn` () -> bool
- `NoThreads` () -> bool
- `NoUtf8Write` () -> bool
- `NoWaitingTop` () -> bool
- `NodePathBreak` () -> int
- `NullRef<T>` () -> ref T
- `ObjectArrayDelegate` (int,Func`2<object[],object>) -> Delegate
- `PartListInfo` (int) -> int
- `PartUOff` (int) -> int
- `PartWeak` (int) -> void
- `PlaceLockWord` (int) -> int
- `PlainPartsBreak` () -> int
- `RefLock` (ref int) -> int
- `RefUnlock` (int) -> void
- `Release` (object) -> void
- `ReleaseElements<T>` (int,int) -> void
- `ReleaseEpoch` () -> void
- `ReleaseThreadStatics` () -> void
- `Retain` (object) -> void
- `RetainContents` (object) -> void
- `RetainElements<T>` (int,int) -> void
- `Rethrow` (object) -> void
- `RipePages` () -> bool
- `RoundEven` (double) -> double
- `RoundEvenF` (float) -> float
- `RuntimeLock` () -> void
- `RuntimeLockHeld` () -> bool
- `RuntimeUnlock` () -> void
- `SccOf` (int) -> int
- `Share` (object) -> void
- `ShareCheck` () -> bool
- `SingleThreaded` () -> bool
- `SizeOf<T>` () -> int
- `SlotWalkBreak` () -> bool
- `Sqrt` (double) -> double
- `SqrtF` (float) -> float
- `StaleHolds` () -> bool
- `StateSafePoint` () -> void
- `StateWanted` () -> bool
- `StateWorkerEnter` () -> void
- `StateWorkerExit` () -> void
- `StaticsEnd` () -> int
- `Take<T>` (int) -> T
- `TakeThrowSite` () -> int
- `ThreadId` () -> int
- `ThreadMode` () -> bool
- `ThrowSites` () -> int
- `TlsBase` () -> int
- `TlsSize` () -> int
- `Truncate` (double) -> double
- `TruncateF` (float) -> float
- `TypeId` (object) -> int
- `TypeIdOf<T>` () -> int
- `TypeName` (object) -> string
- `UnlinkAt` (int,int) -> void
- `UnlinkDependent` (int,int,int) -> void
- `Unreachable` () -> void
- `WeakAny` () -> int
- `WeakDying` (int) -> void
- `WideSizes` () -> bool

#### System.Delegate (1)

- `TargetOf` (int,object) -> object

#### TextScan (4)

- `Eq16` (int,int) -> int
- `Eq16Any3` (int,int,int,int) -> int
- `Lower16` (int,int) -> int
- `Upper16` (int,int) -> int

#### TypeInfo (38)

- `ArrayDeclared` (int) -> int
- `ArrayOf` (int) -> int
- `AssemblyNames` () -> int
- `AssemblyOf` (int) -> int
- `AttributeData` () -> int
- `Attributes` (int) -> int
- `BaseId` (int) -> int
- `BoxOffset` (int) -> int
- `CorElementType` (int) -> int
- `DeclaringId` (int) -> int
- `DelegateArity` (int) -> int
- `ElementId` (int) -> int
- `EnumInfo` (int) -> int
- `FieldPlans` () -> int
- `Flags` (int) -> int
- `Flags2` (int) -> int
- `FullName` (int) -> string
- `GenericArgs` (int) -> int
- `GenericConstraints` (int) -> int
- `GenericParam` (int) -> int
- `GenericParamMethod` (int) -> int
- `Instances` () -> int
- `Interfaces` (int) -> int
- `Invoke` (int,object,object[]) -> object
- `ManifestResources` () -> int
- `Marshaling` (int) -> int
- `Meta` (int) -> int
- `Name` (int) -> string
- `NameTable` () -> int
- `Namespace` (int) -> string
- `Nested` (int) -> int
- `NullableInfo` (int) -> int
- `ProgramTypes` () -> int
- `Rank` (int) -> int
- `ResourceInit` (int,int,int) -> void
- `ResourceUnpack` (int,int,int) -> void
- `Size` (int) -> int
- `Variance` (int) -> int

### 1B. `[System.Runtime.CompilerServices.Intrinsic]` in CoreLib's Mono half

These 20 methods have C# bodies, and the attribute itself is ignored: the compiler replaces a method only if it is on
the name list of section 3. Of the 20, these are replaced: `Object.GetType`, `RuntimeHelpers.GetRawData`,
`RuntimeHelpers.IsBitwiseEquatable`, `RuntimeHelpers.ObjectHasComponentSize`, `Stream.HasOverriddenBeginEndRead` and
`Stream.HasOverriddenBeginEndWrite`. The rest run their bodies: `Array.GetLength`, `GetLowerBound`, `GetElementSize`,
`GetGenericValueImpl` and `SetGenericValueImpl`; `Debugger.Break`; `Math.FusedMultiplyAdd` and
`MathF.FusedMultiplyAdd` (over `CMath`); `JitHelpers.EnumEquals`, `EnumCompareTo` and `DisableInline`;
`RuntimeHelpers.ObjectHasReferences`; and the two `MemoryMarshal.GetArrayDataReference` overloads.

## 2. `[Il2Wasm.Runtime.Intrinsic]` on static fields

Declared in Boundary/Runtime.cs inside `Il2Wasm.Runtime.Rt`; the attribute allows methods and fields. In a module
with threads the field is thread-static (`Lower/Threads.cs`, `Memory/Threads.cs`: a slot in each thread's block);
without threads it is an ordinary static. They are the group machinery's scratch state: queues, counters and flags that
one thread owns at a time. They are separate from the `[System.ThreadStatic]` fields of `Rt`, which are thread-static in
every mode.

| Declaration | Fields |
|---|---|
| link queue | `s_linkQ`, `s_linkN`, `s_linkCap` |
| store waits | `s_waitSlot`, `s_waitObj`, `s_waitVal` |
| join and re-evaluation | `s_joinVisit`, `s_reevQ`, `s_reevN`, `s_reevCap` |
| destroy walk | `s_visitObj`, `s_visitElem`, `s_destroying`, `s_killQ`, `s_killN`, `s_killCap`, `s_storeSlot` |
| hand-over | `s_handFrom`, `s_handSum` |
| cut | `s_cutQ`, `s_cutN`, `s_cutCap`, `s_cutOn` |
| trial | `s_trQ`, `s_trN`, `s_trCap`, `s_trial`, `s_watch`, `s_watchHit` |
| trial, external | `s_trExt` |
| take | `s_tkQ`, `s_tkN`, `s_tkCap`, `s_trOwn` |
| last given | `s_lastC`, `s_lastGiven` |
| arena visit | `s_visitArena`, `s_visitMode`, `s_visitDead` |
| allocation counters (`static long`) | `s_allocated`, `s_allocFlushed` |

## 3. Upstream methods the compiler replaces by name

`IlCompiler.IsUpstreamIntrinsic` (Runtime2.cs, `s_upstreamIntrinsics`) lists them by full type name and method name;
every overload of a name is replaced unless the case says otherwise. The constant propagation reads nothing from their
IL (`Reach/ProgramFacts.Opaque`).

| Method | What it lowers to |
|---|---|
| `BitOperations.LeadingZeroCount`, `TrailingZeroCount`, `PopCount`, `Log2`, `RotateLeft`, `RotateRight` | `clz`, `ctz`, `popcnt`, `31 - clz(v \| 1)` (63 for 64 bits), `rotl`, `rotr` of the operand's width |
| `Unsafe.AsPointer`, `AsRef` | nothing: the address stays |
| `Unsafe.As` | nothing; `As<T>(object)` retains when the plan needs its own count |
| `Unsafe.AreSame`, `IsAddressGreaterThan`, `IsAddressLessThan` | `i32.eq`, `i32.gt_u`, `i32.lt_u` |
| `Unsafe.AddByteOffset`, `SubtractByteOffset`, `ByteOffset` | `i32.add`, `i32.sub`, target minus origin |
| `Unsafe.Copy` | `memory.copy` of `sizeof(T)`; a type that holds counted references is a compile error |
| `Unsafe.CopyBlock`, `CopyBlockUnaligned`, `InitBlock`, `InitBlockUnaligned` | `memory.copy`, `memory.fill` |
| `Unsafe.SkipInit`, `Unsafe.Unbox`, `Unsafe.SizeOf` | a drop; the address plus the object header; a constant |
| `SpanHelpers.memmove`, `Memmove` (non-generic), `memset`, `ClearWithoutReferences` | `memory.copy`, `memory.fill` |
| `Interlocked.Exchange`, `Interlocked.CompareExchange` for byte and ushort only | `i32.atomic.rmw8/16.xchg_u` and `cmpxchg_u`, after a null check of the location |
| `Interlocked.MemoryBarrier`, `Volatile.ReadBarrier`, `Volatile.WriteBarrier` | `atomic.fence` in a module with threads, nothing otherwise |
| `Double.ConvertToIntegerNative<T>`, `Single.ConvertToIntegerNative<T>` | saturating truncation (`trunc_sat`), NaN to 0, clamped to a narrow type's range |
| `RuntimeHelpers.GetRawData`, `IsBitwiseEquatable`, `IsReferenceOrContainsReferences`, `ObjectHasComponentSize` | the object header offset; constants from the type (`IsReferenceOrContainsReferences` is true for a counted type); a test of the type id's flags |
| `Stream.HasOverriddenBeginEndRead`, `HasOverriddenBeginEndWrite` | whether the exact type overrides `BeginRead`/`EndRead` (`BeginWrite`/`EndWrite`), as the CLR answers it |
| `Object.GetType` | a null check, the type id at offset 4 (the exact id under canonical sharing), then `Type.FromId` |

`Activator.CreateInstance<T>()` and `CreateInstance(Type[, nonPublic])` are not on this list: Activation.cs lowers
`RuntimeType.CreateInstanceOfT`, `CreateInstanceMono` and `CallDefaultStructConstructor` for the types the module keeps
(SPEC 6.6). Calls of an import that a plugin made suppressible go through a generated wrapper (`PluginHooks.cs`); there
is no longer an intrinsic for it.

## 4. `[Import(module, name)]` methods

An `[Il2Wasm.Runtime.Import]` method becomes a wasm import (`IlCompiler.FunctionFor`; a plugin's clone may suppress it).
The module is `il2wasm` for all of them, and the host (host/) provides them. Pointer parameters are i32 addresses;
`long` and `double` map to i64 and f64.

| Declared in | Method | Import name |
|---|---|---|
| Engine | `ThreadSpawn` | `thread_spawn` (module il2wasm) |
| Engine | `ProcessorCount` | `processor_count` (module il2wasm) |
| Engine | `MainCanBlock` | `main_can_block` (module il2wasm) |
| Engine | `Write` | `write` (module il2wasm) |
| Engine | `WriteUtf8` | `write_utf8` (module il2wasm) |
| Engine | `ReportException` | `report_exception` (module il2wasm) |
| Engine | `NowMs` | `now_ms` (module il2wasm) |
| Engine | `MonotonicNs` | `monotonic_ns` (module il2wasm) |
| Engine | `CpuTimeNs` | `cpu_time_ns` (module il2wasm) |
| Engine | `SleepMs` | `sleep_ms` (module il2wasm) |
| Engine | `CaptureStack` | `capture_stack` (module il2wasm) |
| Engine | `StackDepth` | `stack_depth` (module il2wasm) |
| Engine | `RandomSeed` | `random_seed` (module il2wasm) |
| Engine | `UtcOffsetMinutes` | `utc_offset_minutes` (module il2wasm) |
| HostOps.Host | `NextCompletion` | `host_next_completion` (module il2wasm) |
| HostOps.Host | `CompletionMessage` | `host_completion_message` (module il2wasm) |
| Interop.Sys.Env | `Block` | `env_block` (module il2wasm) |
| CommandLine | `Block` | `args_block` (module il2wasm) |
| Interop.Sys.Fs | `Open` | `fs_open` (module il2wasm) |
| Interop.Sys.Fs | `Close` | `fs_close` (module il2wasm) |
| Interop.Sys.Fs | `Read` | `fs_read` (module il2wasm) |
| Interop.Sys.Fs | `PRead` | `fs_pread` (module il2wasm) |
| Interop.Sys.Fs | `Write` | `fs_write` (module il2wasm) |
| Interop.Sys.Fs | `PWrite` | `fs_pwrite` (module il2wasm) |
| Interop.Sys.Fs | `LSeek` | `fs_lseek` (module il2wasm) |
| Interop.Sys.Fs | `FStat` | `fs_fstat` (module il2wasm) |
| Interop.Sys.Fs | `Stat` | `fs_stat` (module il2wasm) |
| Interop.Sys.Fs | `FTruncate` | `fs_ftruncate` (module il2wasm) |
| Interop.Sys.Fs | `FSync` | `fs_fsync` (module il2wasm) |
| Interop.Sys.Fs | `Access` | `fs_access` (module il2wasm) |
| Interop.Sys.Fs | `Unlink` | `fs_unlink` (module il2wasm) |
| Interop.Sys.Fs | `MkDir` | `fs_mkdir` (module il2wasm) |
| Interop.Sys.Fs | `RmDir` | `fs_rmdir` (module il2wasm) |
| Interop.Sys.Fs | `Rename` | `fs_rename` (module il2wasm) |
| Interop.Sys.Fs | `Link` | `fs_link` (module il2wasm) |
| Interop.Sys.Fs | `SymLink` | `fs_symlink` (module il2wasm) |
| Interop.Sys.Fs | `ReadLink` | `fs_readlink` (module il2wasm) |
| Interop.Sys.Fs | `OpenDir` | `fs_opendir` (module il2wasm) |
| Interop.Sys.Fs | `ReadDir` | `fs_readdir` (module il2wasm) |
| Interop.Sys.Fs | `CloseDir` | `fs_closedir` (module il2wasm) |
| Interop.Sys.Fs | `GetCwd` | `fs_getcwd` (module il2wasm) |
| Interop.Sys.Fs | `ChDir` | `fs_chdir` (module il2wasm) |
| Interop.Sys.Fs | `ChMod` | `fs_chmod` (module il2wasm) |
| Interop.Sys.Fs | `FChMod` | `fs_fchmod` (module il2wasm) |
| Interop.Sys.Fs | `UTimens` | `fs_utimens` (module il2wasm) |
| Interop.Sys.Fs | `FUTimens` | `fs_futimens` (module il2wasm) |
| (internal calls) | `HostClear` | `console_clear` (module il2wasm) |
| (internal calls) | `HostBindJSImport` | `js_bind_import` (module il2wasm) |
| (internal calls) | `HostInvokeJSImport` | `js_invoke_import` (module il2wasm) |
| (internal calls) | `HostInvokeJSFunction` | `js_invoke_function` (module il2wasm) |
| (internal calls) | `HostCancelPromise` | `js_cancel_promise` (module il2wasm) |
| (internal calls) | `HostResolveOrRejectPromise` | `js_resolve_or_reject_promise` (module il2wasm) |
| (internal calls) | `HostReleaseCSOwnedObject` | `js_release_cs_owned_object` (module il2wasm) |
| BrowserHttpInterop.Host | `CreateController` | `http_create_controller` (module il2wasm) |
| BrowserHttpInterop.Host | `Abort` | `http_abort` (module il2wasm) |
| BrowserHttpInterop.Host | `Dispose` | `http_dispose` (module il2wasm) |
| BrowserHttpInterop.Host | `Fetch` | `http_fetch` (module il2wasm) |
| BrowserHttpInterop.Host | `Status` | `http_status` (module il2wasm) |
| BrowserHttpInterop.Host | `Type` | `http_type` (module il2wasm) |
| BrowserHttpInterop.Host | `Headers` | `http_headers` (module il2wasm) |
| BrowserHttpInterop.Host | `BodyLength` | `http_body_length` (module il2wasm) |
| BrowserHttpInterop.Host | `Body` | `http_body` (module il2wasm) |
| BrowserHttpInterop.Host | `StreamRead` | `http_stream_read` (module il2wasm) |
| Interop.HostName | `HostNameImport` | `host_name` (module il2wasm) |

The `Interop.Sys.Fs`, `Interop.Sys.Env` and related rows of CoreLib are the file system and environment that the stock
libraries' `Interop.Sys` calls reach. **Generated copies:** `Generated/Interop.Boundary.g.cs` of System.Console,
System.IO.Compression, System.IO.MemoryMappedFiles, System.Net.Primitives and System.Security.Cryptography each declare
the same 29 imports (`Interop.Sys.Env.Block` and the 28 `Interop.Sys.Fs.*` rows), with the same names: 145 declarations.
Those libraries, and System.Net.Http (`BrowserHttpInterop.Host`), are not built from source today: tools/BuildCoreLib
builds CoreLib and the five libraries of docs/CORELIB.md section 1, and the framework has the pack's IL for the rest, so
their declarations reach no module. host/http.mjs still provides the `http_*` imports.

Two other routes lead to a call without IL. Library methods marked `[Il2Wasm.Runtime.MissingCapability(...)]`
(Boundary/MissingCapability.cs) throw `PlatformNotSupportedException` where reached, and the build warns (IL2W3001).
P/Invokes and internal calls go through the binding table of docs/CORELIB.md section 7.
