#nullable enable
using System;
using System.Collections.Generic;
using Il2Wasm.Wasm;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Cache;

// PIECE 5'S FILE until impl-1-lowered starts (design-lead-1, shift-1-parallel 20261205-221110), then piece 3's.
// docs/design/SHIFT-1.md 4.3: every request lowering makes of the whole-program compiler that makes a symbol or records a
// note whose order reaches the module, from the inventory docs/design/shift-1-parallel/lowering-inventory.md (90
// members: 62 makers, 10 notes, 9 memos, direct Module writes, the shared _compiling). Shift 6's `needs` routes
// IlCompiler's makers through it; FunctionLowering and its partials call nothing else that makes or notes.
//
// One ISymbols object serves one method's lowering: IlCompiler.SymbolsFor(MethodDesc at) binds the requesting method
// (what IlCompiler._compiling is today: MarkIndirect, the _why* tables, Needs), so no request reads shared state to
// learn who asks. Serially it is IlCompiler's own (each call does what the maker does today). In a parallel wave it is a
// SymbolLog(buffer: true): requests are recorded and answered with stand-ins, and after the wave the logs are applied
// to the compiler in queue order (ApplyTo), then each body is patched (Patch) from stand-ins to the real objects and
// numbers. Applied in queue order, the module gets the same functions, type ids, table slots, literals, scopes and
// notes in the same order as the serial loop: the bytes do not depend on the number of threads.
//
// Kept as piece 1 wrote them (LoweredCodec calls them): Function, Dispatch, Generated, TypeId, Constructed, Literal,
// StaticAddress, Warn, and SymbolKind's first ten numbers.

/// <summary>Lowering's symbol requests and notes (docs/design/SHIFT-1.md 4.3). Every member is abstract (but At), so the
/// compiler checks that IlCompiler's implementation and SymbolLog cover all of them.
/// <para>Stand-in numbers (buffered waves) never reach a body as a bare constant: a type id is emitted with Emitter.Tid
/// (Instr.Ref a TypeIdRef); a table slot with Emitter.I32Fn (Instr.Ref the function itself, the marker the back end
/// already reads for table constants); LinkSite and EhSite are addresses (Emitter.I32Addr); positions and inline scopes
/// live in Instr.Pos/Instr.Inl, fields of their own. A stand-in is negative; SymbolLog.Patch fails (throws) on any
/// negative number it finds unmarked or any stand-in it has no answer for.</para></summary>
internal interface ISymbols
{
    /// <summary>The method whose lowering makes these requests.</summary>
    MethodDesc? At => null;

    // ---- functions
    WasmFunction Function(MethodDesc m);                       // IlCompiler.FunctionFor
    WasmFunction Variant(MethodDesc m, Il2Wasm.IL.Memory.Variant v); // VariantFor
    WasmFunction Dispatch(MethodDesc slot);                     // DispatchFor
    WasmFunction GuardFallback(MethodDesc slot, TypeDesc[] tested); // GuardFallback (the tested set is part of the key)
    /// <summary>Every other maker of a function, by family and key (<see cref="SymbolKind"/>): the runtime's methods by
    /// name, the named compiler parts, the per-type and per-method parts.</summary>
    WasmFunction Generated(SymbolKey key);
    /// <summary>A function lowering fills itself and the module holds (a filter: Filters.MakeFilterFn). Serially it is
    /// added at once; in a wave it is added at the request's place in queue order (the object is the same).</summary>
    WasmFunction OwnFunction(string name, FuncType type);

    // ---- data, globals, numbers
    int TypeId(TypeDesc t);                                    // in a wave: a stand-in id, patched in TypeIdRef
    void Constructed(TypeDesc t);
    IAddress Literal(string s);                                // StringLiteral
    IAddress StaticAddress(TypeDesc owner, int block);         // StaticAddress, EmitStaticAddr
    /// <summary>Data the compiler lays out (FieldData: a field's RVA blob; RdExpression: a shared-code lookup's
    /// expression), by key: Kind Data, Type or Extra as the maker takes them.</summary>
    IAddress? Data(SymbolKey key);
    /// <summary>A module global lowering uses (CanonCtxGlobal, the TLS base): added to the module on first request.</summary>
    WasmGlobal Global(SymbolKey key);
    /// <summary>A function's table slot (Emitter.I32Fn): numbered in request order.</summary>
    int TableSlot(WasmFunction f);
    /// <summary>The numbers the compiler hands out in request order, as an i32.const's address (emit with
    /// Emitter.I32Addr): LinkSite's description index, NewEhSite's clause table.</summary>
    IAddress LinkSite(string description);
    IAddress EhSite(IReadOnlyList<(TypeDesc? Type, WasmFunction? Filter, bool OnePass)> clauses);
    /// <summary>Instr.Pos and Instr.Inl (PositionOf, InlineScopeOf): in a wave, stand-in numbers patched afterwards.</summary>
    int Position(MethodDesc m, int ilOffset);
    int InlineScope(Il2Wasm.IL.Ir.InlineFrame? frame, MethodDesc bodyMethod);

    // ---- notes (no value used by lowering; their order reaches the module or the diagnostics)
    void Note(NoteKind kind, object? a = null, object? b = null, int i = 0);
    void Warn(string id, string message, MethodDesc? at, int ilOffset);
}

/// <summary>The kinds of symbol. The codecs write the number as it is: append only once anything is persisted.</summary>
internal enum SymbolKind : byte
{
    Function = 1, Dispatch, TypeId, Literal, StaticAddress,
    /// <summary>A function the compiler adds by name with no method (rt.eh_push, rt.retain_plain, rt.release_plain,
    /// rt.first_pass, rt.eh_*, rt.on_catch fallback, the delegate null-this stub): Extra is the name.</summary>
    Generated,
    /// <summary>Objects with no request (ISymbolObjects.Resolve): Extra names them.</summary>
    Global, Tag, FieldTag, Address,
    // ---- appended by piece 5 (the maker families of the inventory)
    /// <summary>FunctionFor(CoreMethod("Il2Wasm.Runtime", type, name)): ArenaRt, PartRt, CoreFn, LinkSiteFn, the
    /// Part*/Arena*/UpStore helpers, OnCatchFn, ThrowNew's helper. Extra is "Type.Name".</summary>
    CoreRuntime,
    /// <summary>A compiler part made once per compile with no key (CheckLive, ThrowHook, StoreRefFn, LoadRetainFn,
    /// LinkAtFn, UnlinkAtFn, Rt.* members): Extra is the member's name.</summary>
    Part,
    /// <summary>A host import (TraceImport): Extra is "module.name".</summary>
    Import,
    /// <summary>Per-type parts: IsInstFn, CastFn (Extra ""), UnboxFn (Extra "exact" or ""), CopyAssignFn/ClearLinkedFn
    /// (Extra "copy"/"clear"), StructStoreLockedFn/StructLoadLockedFn (Extra the mode "0"/"1"/"2"), MdArrayCtor (Type the
    /// array, Extra the argument count).</summary>
    IsInst, Cast, Unbox, LinkedStruct, StructLocked, MdArrayCtor,
    /// <summary>Per-method parts: DelegateInvoke (Method the Invoke), DelegateTarget (Method, Type the delegate type or
    /// null, Extra "virtual" or ""), GuardFallback (Method the slot, Extra the tested types' stable names).</summary>
    DelegateInvoke, DelegateTarget, GuardFallback, Variant,
    /// <summary>ThrowNew(name): Extra the exception's name.</summary>
    ThrowNew,
    /// <summary>Data: FieldData (Extra "field", the field by its owner Type and Extra "field:name"), RdExpression (Type).</summary>
    Data, RdExpression,
    /// <summary>A function lowering fills itself (OwnFunction): Extra the name.</summary>
    OwnFunction,
}

/// <summary>The notes of the inventory (class B), with what Note's a, b and i carry.</summary>
internal enum NoteKind : byte
{
    /// <summary>a: TypeDesc (FieldPlans.Boxed).</summary>
    Boxed = 1,
    /// <summary>a: MethodDesc caller, b: MethodDesc callee, i: IL offset (Diagnostics.NoteBlockingWait).</summary>
    BlockingWait,
    /// <summary>a: ArrayType (CanonicalSpecs.NoteCanonStructArray).</summary>
    CanonStructArray,
    /// <summary>no argument (CanonicalSpecs.NoteDynThreadStatics).</summary>
    DynThreadStatics,
    /// <summary>a: the member (DelegateMethods.NoteToken).</summary>
    Token,
    /// <summary>a: TypeDesc (Activation.NoteTypeOf).</summary>
    TypeOf,
    /// <summary>a: TypeDesc (Runtime2.Reflectable; also asks its type id).</summary>
    Reflectable,
    /// <summary>a: (WasmFunction fn, FieldDesc f, IAddress slot) as a tuple; the method is At (IlCompiler.NoteStableStatic).</summary>
    StableStatic,
    /// <summary>a: the RcStats record (IlCompiler.RcStats, measuring mode only).</summary>
    RcStats,
    /// <summary>shift 4's canon sets (CanonicalSpecs.NoteCanon, work/shift-4-dict 79ed69f): a: the key, i: the set (0 Known,
    /// 1 FatSigs, 2 RdOwners, 3 StaticOwners); replayed through IlCompiler.ApplyCanonNote.</summary>
    CanonSpec,
    /// <summary>A recorded side effect (SHIFT-1.md 4.2): an ldstr text the intern table emits (impl-3-tokens' IlLiteral,
    /// Lower/InternTable.cs). a: the string. A plain set addition, replayed in queue order.</summary>
    IlLiteral,
    /// <summary>F2 (Lower/ParallelLowering.cs): a core method looked up for the generated code (IlCompiler.CoreIndirect, from
    /// CoreMethod and TryCoreMethod). a: the MethodDesc.</summary>
    CoreIndirect,
    /// <summary>F2: an inlined callee's facts, recorded as the caller's own (IlCompiler.PlanMethod's Facts.Merge and AddDirectCallees; the
    /// caller is At). a: the callee's MethodSummary.</summary>
    InlinedFacts,
    /// <summary>F2: typeof(T)'s preallocated object noted as an entry (IlCompiler.RtEntry, E4c; also asks T's and RuntimeType's type
    /// ids). a: the TypeDesc.</summary>
    RtEntry,
    /// <summary>F2: the run time a universal template's arena functions call, asked once (IlCompiler.RequestUniversalArena: its flag is
    /// the compiler's, set when the note is replayed, not by a wave thread whose log may be dropped).</summary>
    UnivArena,
}

internal readonly record struct SymbolKey(SymbolKind Kind, TypeDesc? Type, MethodDesc? Method, string? Extra);

