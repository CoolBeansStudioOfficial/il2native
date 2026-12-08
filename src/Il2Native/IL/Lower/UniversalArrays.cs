using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Il2Native.Wasm;
using WOp = Il2Native.Wasm.Op;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// Made vectors of value types (shift 4 piece C step 2, docs/design/SHIFT-4.md 2.3; lead's approval, coord shift-4-arrays 2026-12-06 215441), the
// compiler's half; the run time's is Boundary/DynArrays.cs (UnivArrayId, the side table, the Univ* functions).
// - A value type the program makes no array of has its made vectors over the program's __UniversalCanon[] (the universal array): an object
//   of that type in its header, its elements at 16 + i * size (the element descriptor's size), the exact id after them, and an entry in
//   DynArrays' side table from its address to its exact id while it lives.
// - The universal array is made only when universal code may make or reach such arrays: a universal template's body that makes or accesses
//   an element of a T[] of its universal argument, or an array creator over an element the flow does not follow while universal code is on.
// - Universal code's newarr T, ldelema, ldelem and stelem over T[] go through the method's descriptor (any T[] there: the program's own
//   array of the type, or a made one; both have their elements at 16).
// - The universal array's cases in the run-time functions over types (destroy, retain_contents, rt.exact_tid, rt.array_*) call DynArrays'.
// IL2NATIVE_NO_UNIVERSAL_ARRAYS=1: no universal array; a universal body that makes or accesses a T[]'s element is not lowered (it throws
// PlatformNotSupportedException at run time, as main's programs over such a type do).

public sealed partial class IlCompiler
{
    internal static readonly bool s_noUnivArrays = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNIVERSAL_ARRAYS") == "1";
    /// <summary>IL2NATIVE_NO_UNIVERSAL_MD_ARRAYS=1: no universal md template (__UniversalCanon[*], [,], ...): a made md array of a value type throws
    /// PlatformNotSupportedException, as before (lead shift-4-arrays 001337).</summary>
    internal static readonly bool s_noUnivMdArrays = s_noUnivArrays || Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNIVERSAL_MD_ARRAYS") == "1";

    ArrayType? _univArrayType;
    bool _univArrayFns;

    /// <summary>The program's universal array, made at the first ask (null: IL2NATIVE_NO_UNIVERSAL_ARRAYS, or universal code is off).</summary>
    internal ArrayType? RequestUnivArray()
    {
        if (s_noUnivArrays || !IlContext.UniversalActive) return null;
        var at = _ctx.UniversalCanonType.MakeArrayType();
        Constructed(at); Reflectable(at);
        return at;
    }

    /// <summary>__UniversalCanon[] became a constructed type (made here, or a universal template's field or local names it): the run time
    /// its cases in the type functions call, and the descriptor table its made arrays read.</summary>
    void UnivArrayConstructed()
    {
        if (_univArrayFns) return;
        _univArrayFns = true;
        _univArrayType = _ctx.UniversalCanonType.MakeArrayType();
        TypeId(_ctx.UniversalCanonType); Reflectable(_ctx.UniversalCanonType);
        _ = UnivInfoTable;
        foreach (var n in (string[])["UnivExactId", "UnivElemSize", "UnivCounted", "UnivCopy", "UnivClear", "UnivRetainContents", "UnivDestroy", "UnivArenaClear", "UnivArenaVisit", "UnivArenaIsSlot", "UnivAssign", "UnivRankCode", "UnivNoteImpl", "UnivTypeElemSizeImpl"])
            FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", n));
    }

    WasmFunction? _univTypeElemSize, _univNote, _univMadeDesc;

    /// <summary>The stubs DynArrays' code calls (0: rt.univ_type_elem_size (arrayId) -> size, 1: rt.univ_note (arr, arrayId), 2: rt.univ_made_desc
    /// (typeId) -> descriptor).</summary>
    internal WasmFunction UnivStubFn(int k) => k switch
    {
        0 => _univTypeElemSize ??= Module.AddFunction("rt.univ_type_elem_size", new FuncType([ValType.I32], [ValType.I32])),
        1 => _univNote ??= Module.AddFunction("rt.univ_note", new FuncType([ValType.I32, ValType.I32], [])),
        _ => _univMadeDesc ??= Module.AddFunction("rt.univ_made_desc", new FuncType([ValType.I32], [ValType.I32])),
    };

    /// <summary>The stubs' bodies (late: whether the program has the universal array, and universal templates, is known): DynArrays' and DynLayout's
    /// functions, or unreachable (the callers ask only for an array over the universal array, which a program without it never makes, and for
    /// a made value type's descriptor, which only a universal template's instance has).</summary>
    void EmitUnivArrayStubs()
    {
        if (_univTypeElemSize != null)
        {
            var e = new Emitter(_univTypeElemSize);
            if (_univArrayFns) { e.Get(0); e.Call(DynArraysFn("UnivTypeElemSizeImpl")); } else e.Op(WOp.Unreachable);
        }
        if (_univNote != null)
        {
            var e = new Emitter(_univNote);
            if (_univArrayFns) { e.Get(0); e.Get(1); e.Call(DynArraysFn("UnivNoteImpl")); } else e.Op(WOp.Unreachable);
        }
        if (_univMadeDesc != null)
        {
            var e = new Emitter(_univMadeDesc);
            if (_univMadeDescFn) { e.Get(0); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "DescOf"))); } else e.Op(WOp.Unreachable);
        }
    }

    bool _univMadeDescFn;

    /// <summary>A universal template joined the program (Lower/UniversalLowering.cs NoteUniversalTemplate): its instances are value types made at
    /// run time whose arrays are universal, so rt.univ_made_desc calls DynLayout.DescOf.</summary>
    void UnivArraysOfMadeValues()
    {
        if (_univMadeDescFn || s_noUnivArrays || !IlContext.UniversalActive) return;
        _univMadeDescFn = true;
        FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "DescOf"));
    }

    /// <summary>A round step (CanonicalArrays.cs RequestArrayTemplates): an array creator over an element the flow does not follow, with universal
    /// code on, makes the universal array and the descriptors of the value types such a Type can be (every primitive, and each value type the
    /// program has a Type object of, as a universal template's arguments). True: something was constructed or noted.</summary>
    static readonly bool s_noUnivNamedValues = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNIV_NAMED_VALUES") == "1";

    bool UnivArraysForCreators()
    {
        if (!Facts.ArrayElementUnknown || s_noUnivArrays || !IlContext.UniversalActive) return false;
        bool made = _univArrayType == null;
        RequestUnivArray();
        int before = _univValueTypes.Count;
        foreach (var wk in s_primitives) NoteUniversalValue(_ctx.GetWellKnownType(wk));
        foreach (var vt in new List<TypeDesc>(Facts.TypeObjects)) NoteUniversalValue(vt);
        // (and every value type a name finds (Type.GetType("Pt"), the reflectable ones) or the program boxes: a Type the flow does not follow
        // can be any of them, and its made array needs its descriptor (c927: Pt named only by a string, Array.CreateInstance(pt, 2, 2) threw
        // NotSupportedException). IL2NATIVE_NO_UNIV_NAMED_VALUES=1: typeof's only, as before)
        if (!s_noUnivNamedValues)
        {
            foreach (var vt in new List<TypeDesc>(_reflectableOrder)) if (vt.IsValueType) NoteUniversalValue(vt);
            foreach (var vt in new List<TypeDesc>(_constructedOrder)) if (vt.IsValueType) NoteUniversalValue(vt);
        }
        return made || _univValueTypes.Count != before;
    }

    /// <summary>Whether x is one of the program's universal arrays: __UniversalCanon[], or a universal md template (__UniversalCanon[*], [,], ...).
    /// The run-time functions take either kind (DynArrays: the layout from the header).</summary>
    internal bool IsUnivArray(TypeDesc x) => _univArrayFns && IsUnivArrayType(x);

    /// <summary>Whether x is an array of __UniversalCanon of any rank (whether or not the program made it).</summary>
    internal static bool IsUnivArrayType(TypeDesc x) => x is ArrayType a && a.ElementType == a.Context.UniversalCanonType;

    /// <summary>A round step (CanonicalArrays.cs RequestArrayTemplates): with the universal array made, the universal md templates of the ranks the
    /// program's creators can ask for (every rank when one is not known); true: one was constructed.</summary>
    bool UnivMdTemplatesFor(IEnumerable<int> ranks)
    {
        if (s_noUnivMdArrays || _univArrayType == null || !_typeIds.ContainsKey(_univArrayType)) return false;
        bool made = false;
        foreach (int r in ranks)
        {
            var at = _ctx.UniversalCanonType.MakeArrayType(r);
            if (_constructed.Contains(at)) continue;
            Constructed(at); Reflectable(at);
            made = true;
        }
        return made;
    }

    WasmFunction DynArraysFn(string name) => FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", name));

    /// <summary>rt.exact_tid's case for the universal array (object in local 0): the side table's.</summary>
    internal void EmitUnivArrayExactTid(Emitter e) { e.Get(0); e.Call(DynArraysFn("UnivExactId")); e.Op(WOp.Return); }

    /// <summary>The destroy's case for the universal array (object in local 0): its elements released and its entry removed, then the object and its
    /// size on the stack for the free, as the destroy of an exact type leaves them.</summary>
    internal void EmitUnivArrayDestroy(Emitter e) { e.Get(0); e.Get(0); e.Call(DynArraysFn("UnivDestroy")); }

    /// <summary>retain_contents' case for the universal array (object in local 0).</summary>
    internal void EmitUnivArrayRetainContents(Emitter e) { e.Get(0); e.Call(DynArraysFn("UnivRetainContents")); e.Op(WOp.Return); }

    /// <summary>arena.clear for the universal array (object in local 0): its elements' references released (a member dying with it, its count
    /// zero already, let go as rt.release_live does), its entry removed, and its size left in its word at 16 for arena.free (EmitObjectSize).
    /// </summary>
    internal void EmitUnivArrayArenaClear(Emitter e) { e.Get(0); e.Call(DynArraysFn("UnivArenaClear")); }

    /// <summary>arena.visit for the universal array (object in local 0): Rt.ArenaVisitElement on each reference of each element, by the descriptor
    /// (its element hub is closed, Memory/Groups.cs: the array is cycle-capable with whatever its elements can hold).</summary>
    internal void EmitUnivArrayArenaVisit(Emitter e) { e.Get(0); e.Call(DynArraysFn("UnivArenaVisit")); }

    /// <summary>arena.is_slot for the universal array (object, offset): 2 for a reference of an element, else 0.</summary>
    internal void EmitUnivArrayArenaIsSlot(Emitter e) { e.Get(0); e.Get(1); e.Call(DynArraysFn("UnivArenaIsSlot")); }

    /// <summary>rt.array_*'s case for the universal array (the arguments as the function has them).</summary>
    internal void EmitUnivArrayFn(Emitter e, string kind)
    {
        switch (kind)
        {
            case "rank": e.Get(0); e.Call(DynArraysFn("UnivRankCode")); break;
            case "elem_size": e.Get(0); e.Call(DynArraysFn("UnivElemSize")); break;
            case "counted": e.Get(0); e.Call(DynArraysFn("UnivCounted")); break;
            case "copy": for (int k = 0; k < 5; k++) e.Get(k); e.Call(DynArraysFn("UnivCopy")); break;
            case "clear": for (int k = 0; k < 3; k++) e.Get(k); e.Call(DynArraysFn("UnivClear")); break;
            case "assign": for (int k = 0; k < 3; k++) e.Get(k); e.Call(DynArraysFn("UnivAssign")); break;
            default: throw new InvalidOperationException("rt.array_" + kind + ": no case for the universal array");
        }
        e.Op(WOp.Return);
    }
}

sealed partial class FunctionLowering
{
    /// <summary>Universal code's operations over a T[] of its universal argument (newarr, ldelema, ldelem, stelem); true: lowered here.</summary>
    partial void LowerUniversalArray(Node n, ref bool done)
    {
        if (!IlContext.UniversalActive || n.X is not TypeDesc et || et != et.Context.UniversalCanonType) return;
        if (n.Op is not (Opc.NewArr or Opc.LdElemA or Opc.LdElem or Opc.StElem)) return;
        done = true;
        if (C.RequestUnivArray() == null) { UniversalTrap("an array of a universal type argument (IL2NATIVE_NO_UNIVERSAL_ARRAYS)"); return; }
        switch (n.Op)
        {
            case Opc.NewArr:
                Get(n.A[0]); PushUnivDesc(et);
                E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynTypes", "NewUnivArray")));
                Set(n);
                return;
            case Opc.LdElemA:
                UnivElemAddr(n, et); Set(n);
                return;
            case Opc.LdElem:
                UnivElemAddr(n, et);
                if (n.Kind == VK.Struct) { LoadStruct(n); return; }
                LoadCounted(et, 0, n); Set(n);
                return;
            case Opc.StElem:
            {
                int addr = E.AddLocal(ValType.I32);
                UnivElemAddr(n, et); E.Set(addr);
                StoreAt(addr, 0, n.A[2], et, (n.Moves & 4) != 0, n);
                MovedOut(n);
                return;
            }
        }
    }

    /// <summary>The address of the element an access names, after .NET's null and bounds checks (DynTypes.UnivElemAddr), by the descriptor's size.</summary>
    void UnivElemAddr(Node n, TypeDesc et)
    {
        Get(n.A[0]); Get(n.A[1]); PushUnivDesc(et); E.Op(WOp.Drop); E.Get(_univSize);
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynTypes", "UnivElemAddr")));
    }
}
