#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Il2Native.IL.Memory;

namespace Il2Native.IL.Lower;

/// <summary>
/// Universal canonical code, the compiler's half of the run-time layout: the descriptor table and the
/// field specs of the universal definitions that Boundary/DynLayout.cs reads (DynLayout.Info). CoreRT kept these facts per type in its
/// native layout (NativeLayoutVertexNode's GC layout and field layout vertices, MIT); here they are one blob made when the ids are final.
///
/// Blob: [__UniversalCanon's id, descriptor count n, n × (type id, descriptor address) ascending by id, definition count m,
/// m × (definition id, fixed base, field count, field blob address, flags)], then the descriptors and the field blobs. A descriptor is
/// DynLayout's record: [size, align, flags, type id, boxed id, reference count k, k offsets, a Nullable's underlying descriptor or 0].
/// </summary>
public sealed partial class IlCompiler
{
    static readonly bool s_traceUniv = Environment.GetEnvironmentVariable("IL2NATIVE_TRACE_UNIVERSAL") == "1";
    readonly List<TypeDesc> _univTemplates = [];
    readonly HashSet<TypeDesc> _univTemplateSet = [];
    readonly List<TypeDesc> _univValueTypes = [];
    readonly HashSet<TypeDesc> _univValueSet = [];
    Blob? _univInfo;

    /// <summary>The universal templates made (Lower/OpenGenerics.cs).</summary>
    internal IReadOnlyList<TypeDesc> UniversalTemplates => _univTemplates;

    /// <summary>DynLayout.Info's blob (made when universal code first needs it; filled by FillUnivInfo).</summary>
    internal Blob UnivInfoTable => _univInfo ?? Stand("univ info", () => new Blob { Bytes = new byte[8], Align = 4 }, () => _univInfo ??= DataBlob(new byte[8], 4)); // (in a job: at the join)

    readonly Dictionary<TypeDesc, (LowGlobal, LowGlobal)> _univCtx = new();

    /// <summary>A universal template's context cache: the exact id its thread's last universal method ran for, and that id's made layout.</summary>
    internal (LowGlobal Exact, LowGlobal Layout) UnivCtxGlobals(TypeDesc template)
    {
        if (_univCtx.TryGetValue(template, out var g)) return g;
        // (in a job: stand-in globals, made at the join)
        if (InJob) return (Stand(("univ exact", template), () => new LowGlobal("univ.exact " + template, VK.I32, true, -1), () => UnivCtxGlobals(template).Item1),
            Stand(("univ layout", template), () => new LowGlobal("univ.layout " + template, VK.I32, true, 0), () => UnivCtxGlobals(template).Item2));
        g = (new LowGlobal("univ.exact " + template, VK.I32, true, -1), new LowGlobal("univ.layout " + template, VK.I32, true, 0));
        Module.Globals.Add(g.Item1); Module.Globals.Add(g.Item2);
        _univCtx[template] = g;
        return g;
    }

    readonly LowFunction?[] _univLocked = new LowFunction?[3];

    /// <summary>Threads.cs's rt.store_struct_locked / rt.store_struct_moved / rt.load_struct_locked over a descriptor: (dst, src, desc). A
    /// store exchanges each reference under its place's lock (rt.store_ref; counted first unless kind 1 moves it in; the old one released)
    /// and copies the bytes between them; a load copies the bytes, then reads each reference again under its lock, counted (rt.load_retain).
    /// The descriptor's reference offsets are ascending.</summary>
    internal LowFunction UnivStructLockedFn(int kind)
    {
        if (_univLocked[kind] is { } have) return have;
        if (InJob) return StandFn(("univ locked", kind), kind == 2 ? "rt.univ_load_locked" : kind == 1 ? "rt.univ_store_moved" : "rt.univ_store_locked", new LowSig([VK.I32, VK.I32, VK.I32], []), () => UnivStructLockedFn(kind)); // (at the join)
        var f = Module.AddFunction(kind == 2 ? "rt.univ_load_locked" : kind == 1 ? "rt.univ_store_moved" : "rt.univ_store_locked", new LowSig([VK.I32, VK.I32, VK.I32], []));
        _univLocked[kind] = f;
        var e = new LowBuilder(f);
        int n = e.AddLocal(VK.I32), i = e.AddLocal(VK.I32), off = e.AddLocal(VK.I32), at = e.AddLocal(VK.I32);
        e.Get(2); e.Load(LOp.I32Load, DescRefCount); e.Set(n);
        void Copy(int from, int to)
        {
            // memcpy(dst + from, src + from, to - from) when to > from
            e.Get(to); e.Get(from); e.Op(LOp.I32GtS);
            e.If();
            e.Get(0); e.Get(from); e.Op(LOp.I32Add); e.Get(1); e.Get(from); e.Op(LOp.I32Add); e.Get(to); e.Get(from); e.Op(LOp.I32Sub); e.Emit(LOp.MemoryCopy);
            e.End();
        }
        if (kind == 2) { e.Get(0); e.Get(1); e.Get(2); e.Load(LOp.I32Load, 0); e.Emit(LOp.MemoryCopy); }
        var done = e.Block(); var top = e.Loop();
        e.Get(i); e.Get(n); e.Op(LOp.I32GeU); e.BrIf(done);
        e.Get(2); e.Get(i); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Load(LOp.I32Load, DescRefs); e.Set(off);
        if (kind == 2)
        {
            e.Get(0); e.Get(off); e.Op(LOp.I32Add);
            e.Get(1); e.Get(off); e.Op(LOp.I32Add); e.Call(LoadRetainFn);
            e.Store(LOp.I32Store);
        }
        else
        {
            Copy(at, off);
            e.Get(0); e.Get(off); e.Op(LOp.I32Add);
            e.Get(1); e.Get(off); e.Op(LOp.I32Add); e.Load(LOp.I32Load); if (kind == 0) e.Call(Rt.Retain);
            e.Call(StoreRefFn); e.Call(Rt.Release);
            e.Get(off); e.I32(4); e.Op(LOp.I32Add); e.Set(at);
        }
        e.Get(i); e.I32(1); e.Op(LOp.I32Add); e.Set(i);
        e.Br(top);
        e.End(); e.End();
        if (kind != 2) { int size = e.AddLocal(VK.I32); e.Get(2); e.Load(LOp.I32Load, 0); e.Set(size); Copy(at, size); }
        return f;
    }

    /// <summary>The run time lowering calls for a node of universal code, by lowering's own tests: a box or unbox of a universal value
    /// (FunctionLowering.LowerUniversal: DynLayout.BoxValue, UnboxValue), an operation over a vector of the universal argument (LowerUniversalArray:
    /// DynTypes.NewUnivArray, UnivElemAddr), and the counts of a universal value a node loads, stores, copies or drops (UniversalCounts:
    /// DynLayout.RetainAt, ReleaseAt). The scan declares them per node (Dependencies.cs ShapeOf); (type, name) of Il2Native.Runtime.</summary>
    internal static void UniversalNodeHelpers<T>(T n, Action<string, string> helper) where T : IIrNode<T>
    {
        if (n.Op == Opc.Box && n.X is TypeDesc bt && Kinds.IsUniversal(bt)) helper("DynLayout", "BoxValue");
        if (n.Op == Opc.UnboxAny && n.X is TypeDesc ut && Kinds.IsUniversal(ut)) helper("DynLayout", "UnboxValue");
        if (n.X is TypeDesc et && et == et.Context.UniversalCanonType)
        {
            if (n.Op == Opc.NewArr) helper("DynTypes", "NewUnivArray");
            else if (n.Op is Opc.LdElemA or Opc.LdElem or Opc.StElem) helper("DynTypes", "UnivElemAddr");
        }
        if (n.Type is { } vt && Kinds.IsUniversal(vt) || n.X is TypeDesc xt && Kinds.IsUniversal(xt) || n.X is FieldDesc f && Kinds.IsUniversal(f.FieldType))
        {
            helper("DynLayout", "RetainAt");
            helper("DynLayout", "ReleaseAt");
        }
    }

    /// <summary>Boundary/DynLayout.cs's descriptor words (ORefCount, ORefs).</summary>
    internal const int DescRefCount = 20, DescRefs = 24, DescFRef = 1, DescFHasRefs = 2;

    /// <summary>A universal template joins the program: its definition's field specs and the descriptors of the value types it may run over.</summary>
    internal void NoteUniversalTemplate(TypeDesc t)
    {
        if (!_univTemplateSet.Add(t)) return;
        _univTemplates.Add(t);
        if (s_traceUniv)
            foreach (var f in ((DefType)t).GetFields())
                if (!f.IsStatic) Console.Error.WriteLine($"universal template {t}: field {f.GetName()} {(f.Offset.IsIndeterminate ? "?" : f.Offset.AsInt.ToString())}, size {(((DefType)t).InstanceByteCount.IsIndeterminate ? "?" : ((DefType)t).InstanceByteCount.AsInt.ToString())}");
        _ = UnivInfoTable;
        // (the runtime the destroy of its objects calls: requested while the program is reached)
        if (!t.IsValueType) { FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "ReleaseFields")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "InstanceSize")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "RetainFields")); }
        TypeId(t); Reflectable(t); TypeId(t.GetTypeDefinition()); Reflectable(t.GetTypeDefinition());
        // (a class template's objects are made at run time (Activator, a made type's constructor): a constructed type, so that
        // dispatch, destroy and the cycle analysis see it (c660: Node -> Holder<__UniversalCanon> -> Pair.Ref -> Node)).
        if (!t.IsValueType) Constructed(t);
        TypeId(_ctx.UniversalCanonType); Reflectable(_ctx.UniversalCanonType);
        // (every primitive, and every value type the program has a Type object of: what a MakeGenericType over a found type can name)
        foreach (var wk in s_primitives) NoteUniversalValue(_ctx.GetWellKnownType(wk));
        var typeObjects = new List<TypeDesc>(Facts.TypeObjects);
        foreach (var vt in typeObjects) NoteUniversalValue(vt);
        // (the field types of the definition that are concrete: their ids, and the definitions of the instances over the parameters)
        foreach (var f in ((MetadataType)t.GetTypeDefinition()).GetFields())
            if (!f.IsStatic || (!f.IsLiteral && !f.HasRva && !f.IsThreadStatic)) NoteFieldType(f.FieldType);
        if (UnivStatics(t).Count > 0) FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "StaticAddress"));
        // (the made vectors of value types its code or its fields' types make: Lower/UniversalArrays.cs)
        RequestUnivArray(); UnivArraysOfMadeValues();
    }

    static readonly WellKnownType[] s_primitives =
    [
        WellKnownType.Boolean, WellKnownType.Char, WellKnownType.SByte, WellKnownType.Byte, WellKnownType.Int16, WellKnownType.UInt16,
        WellKnownType.Int32, WellKnownType.UInt32, WellKnownType.Int64, WellKnownType.UInt64, WellKnownType.IntPtr, WellKnownType.UIntPtr,
        WellKnownType.Single, WellKnownType.Double,
    ];

    void NoteFieldType(TypeDesc ft)
    {
        switch (ft)
        {
            case GenericParameterDesc or SignatureVariable: return;
            case ArrayType at: NoteFieldType(at.ElementType); return;
            case MetadataType { HasInstantiation: true } mt when mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || AnyGenericParameter(mt.Instantiation):
                NoteSpecDef(mt.GetTypeDefinition());
                foreach (var a in mt.Instantiation) NoteFieldType(a);
                return;
            default:
                if (ft.IsValueType) NoteUniversalValue(ft); else TypeId(ft);
                return;
        }
    }

    /// <summary>The statics of a universal definition laid out per made instance at run time (not thread statics, literals or data fields).</summary>
    internal static List<FieldDesc> UnivStatics(TypeDesc def)
    {
        var l = new List<FieldDesc>();
        foreach (var f in ((MetadataType)def.GetTypeDefinition()).GetFields()) if (f.IsStatic && !f.IsLiteral && !f.HasRva && !f.IsThreadStatic) l.Add(f);
        return l;
    }

    static bool AnyGenericParameter(Instantiation inst)
    {
        foreach (var a in inst) if (a.IsGenericParameter) return true;
        return false;
    }

    /// <summary>The words as little-endian bytes (a blob's contents).</summary>
    static byte[] WordBytes(List<int> w)
    {
        var b = new byte[4 * w.Count];
        for (int i = 0; i < w.Count; i++) BitConverter.TryWriteBytes(b.AsSpan(4 * i), w[i]);
        return b;
    }

    /// <summary>The value types with an id, by final id.</summary>
    List<TypeDesc> UnivValueTypesByFinal(Func<TypeDesc, int> final)
    {
        var vts = new List<TypeDesc>();
        foreach (var t in _univValueTypes) if (_typeIds.ContainsKey(t)) vts.Add(t);
        vts.Sort((a, b) => final(a).CompareTo(final(b)));
        return vts;
    }

    internal static List<FieldDesc> OwnInstanceFields(TypeDesc t)
    {
        var l = new List<FieldDesc>();
        foreach (var f in t.GetFields()) if (!f.IsStatic) l.Add(f);
        return l;
    }

    /// <summary>A static's index among UnivStatics (DynLayout's order).</summary>
    internal static int UnivStaticIndex(FieldDesc f)
    {
        var typical = f.GetTypicalFieldDefinition();
        int i = 0;
        foreach (var g in UnivStatics(f.OwningType)) { if (g == typical) return i; i++; }
        throw new InvalidOperationException($"{f}: not a laid-out static of a universal definition");
    }

    /// <summary>A value type a universal argument or element can be: its descriptor is in the table.</summary>
    void NoteUniversalValue(TypeDesc t)
    {
        if (!t.IsValueType || t is not DefType dt || t.IsGenericDefinition || t.IsCanonicalSubtype(CanonicalFormKind.Any)
            || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || dt is MetadataType { IsByRefLike: true } || !_univValueSet.Add(t)) return;
        _univValueTypes.Add(t);
        TypeId(t); Reflectable(t);
        if (t.IsNullable) NoteUniversalValue(t.Instantiation[0]);
        foreach (var f in dt.GetFields()) if (!f.IsStatic && f.FieldType.IsValueType) NoteUniversalValue(f.FieldType);
    }

    /// <summary>The offsets of the references in a value of the type (nested structs flattened, inline arrays expanded).</summary>
    static void RefOffsets(DefType t, int at, List<int> o)
    {
        int count = 1, stride = 0;
        // (an inline array: its one field repeated to the type's size)
        var inst = OwnInstanceFields(t);
        if (inst.Count == 1 && t is MetadataType { IsValueType: true } im && im.IsInlineArray)
        {
            stride = Kinds.Of(inst[0].FieldType) == VK.Struct ? ((DefType)inst[0].FieldType).InstanceFieldSize.AsInt : Kinds.SizeOf(inst[0].FieldType);
            count = stride == 0 ? 1 : t.InstanceFieldSize.AsInt / stride;
        }
        for (int r = 0; r < count; r++)
            foreach (var f in inst)
            {
                int off = at + IlContext.FieldOffset(f) + r * stride;
                var ft = f.FieldType;
                if (Kinds.Of(ft) == VK.Ref) o.Add(off);
                else if (Kinds.Of(ft) == VK.Struct && ((DefType)ft).ContainsGCPointers) RefOffsets((DefType)ft, off, o);
            }
    }

    /// <summary>A field type of a universal definition as a spec expression over its parameters (DynTypes' language).</summary>
    bool UnivExpr(TypeDesc t, List<int> o, Func<TypeDesc, int> final)
    {
        switch (t)
        {
            case GenericParameterDesc { Kind: GenericParameterKind.Type } gp: o.Add(0); o.Add(gp.Index); return true;
            case GenericParameterDesc gm: o.Add(5); o.Add(gm.Index); return true;
            case SignatureTypeVariable sv: o.Add(0); o.Add(sv.Index); return true;
            case SignatureMethodVariable smv: o.Add(5); o.Add(smv.Index); return true;
            case ArrayType { IsSzArray: true } at when at.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || HasParam(at): o.Add(3); return UnivExpr(at.ElementType, o, final);
            case MetadataType { HasInstantiation: true } mt when HasParam(mt):
            {
                var def = mt.GetTypeDefinition();
                if (!_typeIds.ContainsKey(def)) return false;
                o.Add(2); o.Add(final(def)); o.Add(mt.Instantiation.Length);
                foreach (var a in mt.Instantiation) if (!UnivExpr(a, o, final)) return false;
                return true;
            }
            default:
                if (!_typeIds.ContainsKey(t)) return false;
                o.Add(1); o.Add(final(t));
                return true;
        }
    }

    static bool AnyHasParam(Instantiation inst)
    {
        foreach (var a in inst) if (HasParam(a)) return true;
        return false;
    }

    static bool HasParam(TypeDesc t) => t switch
    {
        GenericParameterDesc or SignatureVariable => true,
        ParameterizedType pt => HasParam(pt.ParameterType),
        MetadataType { HasInstantiation: true } mt => AnyHasParam(mt.Instantiation),
        _ => false,
    };

    /// <summary>Where a universal template's objects keep their exact id: the word after the fields of its first base whose layout does not
    /// depend on a universal argument (its own fields, laid out at run time, follow the word).</summary>
    internal static int UniversalHiddenOffset(TypeDesc t)
    {
        var b = t.BaseType;
        while (b != null && IlContext.HasUniversal(b)) b = b.BaseType;
        int end = b is DefType bd ? bd.InstanceByteCountUnaligned.AsInt : IlContext.ObjectHeader;
        return (end + 3) & ~3;
    }

    /// <summary>The destroy of a universal template's object (the destroy writer calls it; true: done): its fields' references released through
    /// the made type's layout, then the object and its size on the stack for the free, as the destroy of an exact type leaves them.</summary>
    internal bool TryUniversalDestroy(LowBuilder e, TypeDesc x)
    {
        if (!IlContext.IsUniversalTemplate(x) || x.IsValueType) return false;
        // (the fields of its bases whose layout is the compiler's (below the hidden word): released as an exact type's are)
        for (var b = x.BaseType; b != null && !b.IsObject; b = b.BaseType)
        {
            if (IlContext.HasUniversal(b)) continue;
            foreach (var fd in b.GetFields())
            {
                if (fd.IsStatic) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) ReleaseField(e, () => e.Get(0), fd);
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(LOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
            }
        }
        int ho = IlContext.HiddenIdOffset((DefType)x);
        e.Get(0); e.Get(0); e.Load(LOp.I32Load, ho); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "ReleaseFields")));
        e.Get(0); e.Get(0); e.Load(LOp.I32Load, ho); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "InstanceSize")));
        return true;
    }

    /// <summary>The retain of every field of a universal template's object (the case of the field-retain writer for the type; true: done).</summary>
    internal bool TryUniversalRetainFields(LowBuilder e, TypeDesc x, int tid, int finalId)
    {
        if (!IlContext.IsUniversalTemplate(x) || x.IsValueType) return false;
        int ho = IlContext.HiddenIdOffset((DefType)x);
        e.Get(tid); e.I32(finalId); e.Op(LOp.I32Eq); e.If();
        // (the fields of its bases whose layout is the compiler's)
        for (var b = x.BaseType; b != null && !b.IsObject; b = b.BaseType)
        {
            if (IlContext.HasUniversal(b)) continue;
            foreach (var fd in b.GetFields())
            {
                if (fd.IsStatic || !Kinds.Counted(fd.FieldType)) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) { e.Get(0); e.Load(LOp.I32Load, IlContext.FieldOffset(fd)); e.Call(Rt.Retain); e.Drop(); }
                else { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(LOp.I32Add); e.Call(Rt.RetainStruct(fd.FieldType)); }
            }
        }
        e.Get(0); e.Get(0); e.Load(LOp.I32Load, ho); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "RetainFields")));
        e.Return(); e.End();
        return true;
    }

    // ---- the cycle groups (Lower/Groups.cs's arena functions): a universal template's own fields are laid out at
    // run time, so their Inside slots are found through the made layout, by the template's mask of Inside fields.

    /// <summary>The Inside fields of a level (the template itself or a universal base) as a mask by DynLayout's field index.</summary>
    long UniversalInsideMask(TypeDesc level, IGroupFacts g)
    {
        long mask = 0;
        foreach (var f in level.GetFields())
            if (!f.IsStatic && Kinds.Counted(f.FieldType) && g.IsInsideField(f) && FunctionLowering.UnivFieldIndex(f) is var i and < 64) mask |= 1L << i;
        return mask;
    }

    /// <summary>The run time the arena functions of a universal template call (asked while the program is lowered: the arena functions are made
    /// after the last compile).</summary>
    internal void RequestUniversalArena()
    {
        if (_univArenaAsked) return;
        if (InJob) { Later(RequestUniversalArena); return; } // (at the join)
        _univArenaAsked = true;
        foreach (var n in (string[])["ArenaVisitFields", "ArenaIsSlotField", "ArenaClearFields", "InstanceSize"]) FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", n));
    }
    bool _univArenaAsked;

    /// <summary>Lower/Groups.cs's arena functions for a universal template's object (object in local 0; true: done): kind 0 arena.clear, 1
    /// arena.visit, 2 arena.is_slot (offset in local 1, the answer left), 3 the object's size (left on the stack, for arena.free).</summary>
    internal bool TryUniversalArena(int kind, LowBuilder e, TypeDesc x, IGroupFacts g)
    {
        if (!IlContext.IsUniversalTemplate(x) || x.IsValueType) return false;
        int ho = IlContext.HiddenIdOffset((DefType)x);
        void Exact() { e.Get(0); e.Load(LOp.I32Load, ho); }
        LowFunction Rt2(string name) => FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", name));
        // (the fields of the bases laid out by the compiler, below the hidden word)
        var fixedFields = new List<FieldDesc>();
        var levels = new List<TypeDesc>();
        for (TypeDesc? c = x; c != null && !c.IsObject; c = c.BaseType)
            if (IlContext.HasUniversal(c)) levels.Add(c);
            else foreach (var f in c.GetFields()) if (!f.IsStatic && Kinds.Counted(f.FieldType)) fixedFields.Add(f);
        List<int> FixedInside()
        {
            var offs = new List<int>();
            foreach (var f in fixedFields)
            {
                if (!g.IsInsideField(f)) continue;
                if (Kinds.Of(f.FieldType) == VK.Ref) offs.Add(IlContext.FieldOffset(f));
                else foreach (var l in ReferenceLeaves(f.FieldType)) offs.Add(IlContext.FieldOffset(f) + l.Off);
            }
            return offs;
        }
        switch (kind)
        {
            case 3:
                Exact(); e.Call(Rt2("InstanceSize"));
                return true;
            case 0:
                foreach (var fd in fixedFields)
                {
                    if (Checked)
                    {
                        if (Kinds.Of(fd.FieldType) == VK.Ref) { e.Get(0); e.Load(LOp.I32Load, IlContext.FieldOffset(fd)); e.Call(ReleaseLiveFn); }
                        else foreach (var (off, _) in ReferenceLeaves(fd.FieldType)) { e.Get(0); e.Load(LOp.I32Load, IlContext.FieldOffset(fd) + off); e.Call(ReleaseLiveFn); }
                    }
                    else if (Kinds.Of(fd.FieldType) == VK.Ref) ReleaseField(e, () => e.Get(0), fd);
                    else { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(LOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
                }
                e.Get(0); Exact(); e.I32(Checked ? 1 : 0); e.Call(Rt2("ArenaClearFields"));
                return true;
            case 1:
                foreach (var off in FixedInside()) { e.Get(0); e.I32(off); e.Op(LOp.I32Add); e.Call(ArenaRt("ArenaVisit")); }
                for (int d = 0; d < levels.Count; d++)
                    if (UniversalInsideMask(levels[d], g) is var mask and not 0) { e.Get(0); Exact(); e.I32(d); e.I64(mask); e.Call(Rt2("ArenaVisitFields")); }
                EmitVisitDependents(e, x, g);
                return true;
            case 2:
            {
                int any = 0;
                foreach (var off in FixedInside()) { e.Get(1); e.I32(off); e.Op(LOp.I32Eq); if (any++ > 0) e.Op(LOp.I32Or); }
                for (int d = 0; d < levels.Count; d++)
                    if (UniversalInsideMask(levels[d], g) is var mask and not 0)
                    {
                        e.Get(0); Exact(); e.I32(d); e.I64(mask); e.Get(1); e.Call(Rt2("ArenaIsSlotField"));
                        if (any++ > 0) e.Op(LOp.I32Or);
                    }
                if (any == 0) e.I32(0);
                return true;
            }
        }
        return false;
    }

    readonly LowFunction?[] _univLinked = new LowFunction?[3];

    /// <summary>(dst, src, desc, oldGoes): a universal value stored where its references may land in Inside slots (a build with cycle groups): each
    /// reference stored through its address as any such store (linked at its slot, the old one unlinked: Rt.LinkAt answers a plain store for a slot
    /// that is no member's Inside one), then the bytes; kind 0 counts the copy's references, 1 moves them in, 2 stores null over each (a release: src unused, the bytes kept). Lower/Groups.cs's LinkedStructFn over a
    /// descriptor; threads: each reference in its store's region, as EmitLinkedStructThreaded.</summary>
    internal LowFunction UnivLinkedFn(int kind)
    {
        if (_univLinked[kind] is { } have) return have;
        if (InJob) return StandFn(("univ linked", kind), kind == 0 ? "rt.univ_copy_assign_linked" : kind == 1 ? "rt.univ_move_assign_linked" : "rt.univ_release_linked", new LowSig([VK.I32, VK.I32, VK.I32, VK.I32], []), () => UnivLinkedFn(kind)); // (at the join)
        var f = Module.AddFunction(kind == 0 ? "rt.univ_copy_assign_linked" : kind == 1 ? "rt.univ_move_assign_linked" : "rt.univ_release_linked", new LowSig([VK.I32, VK.I32, VK.I32, VK.I32], []));
        _univLinked[kind] = f;
        var e = new LowBuilder(f);
        int n = e.AddLocal(VK.I32), i = e.AddLocal(VK.I32), off = e.AddLocal(VK.I32), slot = e.AddLocal(VK.I32), v = e.AddLocal(VK.I32), old = e.AddLocal(VK.I32), took = e.AddLocal(VK.I32);
        e.Get(2); e.Load(LOp.I32Load, DescRefCount); e.Set(n);
        var done = e.Block(); var top = e.Loop();
        e.Get(i); e.Get(n); e.Op(LOp.I32GeU); e.BrIf(done);
        e.Get(2); e.Get(i); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Load(LOp.I32Load, DescRefs); e.Set(off);
        e.Get(0); e.Get(off); e.Op(LOp.I32Add); e.Set(slot);
        if (ThreadBuild) { e.Get(slot); e.Call(CoreFn("Rt", "StoreLockAtIf")); e.Set(took); }
        if (kind == 2) e.I32(0); else { e.Get(1); e.Get(off); e.Op(LOp.I32Add); e.Load(LOp.I32Load); if (kind == 0) e.Call(Rt.Retain); }
        e.Get(slot); e.Call(LinkAtFn); e.Set(v);
        if (ThreadBuild)
        {
            e.Get(took); e.I32(1); e.Op(LOp.I32Eq);
            e.If(VK.I32); e.Get(slot); e.Get(v); e.Call(CoreFn("Rt", "RegionExchange"));
            e.Else(); e.Get(slot); e.Get(v); e.Call(StoreRefFn); e.End();
            e.Set(old);
        }
        else
        {
            e.Get(3); e.If(VK.I32); e.Get(slot); e.Load(LOp.I32Load); e.Else(); e.I32(0); e.End(); e.Set(old);
            e.Get(slot); e.Get(v); e.Store(LOp.I32Store);
        }
        e.Get(old); e.Get(slot); e.Call(UnlinkAtFn);
        if (ThreadBuild) { e.Get(took); e.Call(CoreFn("Rt", "StoreUnlockIf")); }
        e.Get(i); e.I32(1); e.Op(LOp.I32Add); e.Set(i);
        e.Br(top);
        e.End(); e.End();
        // (the other bytes; the references are the same words by now)
        if (kind != 2) { e.Get(0); e.Get(1); e.Get(2); e.Load(LOp.I32Load, 0); e.Emit(LOp.MemoryCopy); }
        return f;
    }

    /// <summary>The bytes an object of a universal template's made instance takes, for an allocation (the exact id in the local); false: not universal.</summary>
    internal bool PushUniversalInstanceSize(LowBuilder e, TypeDesc t, int exactLocal)
    {
        if (!IlContext.IsUniversalTemplate(t) || t.IsValueType) return false;
        e.Get(exactLocal); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "InstanceSize")));
        return true;
    }

    // ---- Generics.IsNullable, IsEnum and Implements over a universal T (UniversalGenericsHook)
    readonly Dictionary<TypeDesc, Blob> _univImplements = [];
    LowFunction? _univIdAnswer;

    /// <summary>A Generics intrinsic over a type argument known at run time only: the hook answers it.</summary>
    internal static bool AnyUniversalArgument(MethodDesc m)
    {
        for (int i = 0; i < m.Instantiation.Length; i++) if (m.Instantiation[i].IsCanonicalSubtype(CanonicalFormKind.Universal)) return true;
        return false;
    }

    partial void UniversalGenericsHook(FunctionLowering fl, string key, MethodDesc m, FNode n, LowBuilder e, ref bool done)
    {
        var t = m.Instantiation[0];
        if (key is "Generics.New" or "Generics.NewOfNullableArg")
        {
            UniversalGenericsNew(fl, key, m, n, e);
            done = true;
            return;
        }
        if (key == "Generics.Implements")
        {
            // (the generic definition is a constant; the answer is T's exact id's, from the table FillUnivInfo writes for this definition)
            e.Drop();
            var gi = GenericDefinition(n.A[0]);
            if (!_univImplements.TryGetValue(gi, out var table))
                table = Stand(("univ implements", gi), () => new Blob { Bytes = new byte[4], Align = 4 }, () => _univImplements.TryGetValue(gi, out var b) ? b : _univImplements[gi] = DataBlob(new byte[4], 4)); // (in a job: at the join)
            e.I32Addr(table); fl.PushUniversalDescriptor(t); e.Load(LOp.I32Load, 12); e.Call(UnivIdAnswerFn);
            done = true;
            return;
        }
        fl.PushUniversalDescriptor(t); e.Load(LOp.I32Load, 8);
        e.I32(key == "Generics.IsNullable" ? 4 : 8); e.Op(LOp.I32And);
        e.I32(0); e.Op(LOp.I32Ne);
        done = true;
    }

    /// <summary>Generics.New&lt;T&gt;("Open`1") over a universal T (EqualityComparer&lt;T&gt;.Default's GenericEqualityComparer&lt;T&gt;): the made
    /// instance of the definition over T's exact type (over T's underlying type for NewOfNullableArg), DynLayout.MadeInstanceFor, an object of it
    /// (DynTypes.Allocate) and the universal template's parameterless constructor on it. The template joins the program here (TypeId). A
    /// definition of several parameters, one without a universal template or without that constructor, and an exact type that is the program's
    /// own instance throw PlatformNotSupportedException, as today.</summary>
    void UniversalGenericsNew(FunctionLowering fl, string key, MethodDesc m, FNode n, LowBuilder e)
    {
        e.Drop();
        var gd = GenericDefinition(n.A[0]);
        var univ = _ctx.UniversalCanonType;
        DefType? template = null;
        if (m.Instantiation.Length == 1 && gd.Instantiation.Length == 1)
            try { template = (DefType)gd.MakeInstantiatedType(univ); } catch (TypeSystemException) { }
        bool ok = template != null && IlContext.IsUniversalTemplate(template) && template.GetTypeDefinition() is MetadataType { IsValueType: false } td
            && UniversalParametersOk(td) && template.GetDefaultConstructor() != null;
        if (!ok)
        {
            e.I32Addr(StringLiteral(key + " of " + gd + " over a type argument"));
            e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "Unsupported")));
            e.Unreachable();
            return;
        }
        TypeId(template!); // (the template joins, NoteUniversalTemplate: its definition's layout entry, which MadeInstanceFor's template needs)
        Constructed(template!);
        TypeId(gd); Reflectable(gd);
        int o = e.AddLocal(VK.I32);
        e.Tid(TypeId(gd)); fl.PushUniversalDescriptor(m.Instantiation[0]); e.I32(key == "Generics.NewOfNullableArg" ? 1 : 0);
        e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynLayout", "MadeInstanceFor")));
        e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "Allocate")));
        e.Tee(o);
        e.Call(FunctionFor(template!.GetDefaultConstructor()!));
        e.Get(o);
    }

    /// <summary>rt.univ_id_answer(table, id): the answer the table [n, (id, answer) * n] gives an id; an id it lacks (a value type no universal
    /// template was seen to run over) throws PlatformNotSupportedException (DynTypes.Unsupported).</summary>
    LowFunction UnivIdAnswerFn
    {
        get
        {
            if (_univIdAnswer is { } have) return have;
            if (InJob) return StandFn("rt.univ_id_answer", "rt.univ_id_answer", new LowSig([VK.I32, VK.I32], [VK.I32]), () => UnivIdAnswerFn); // (at the join)
            var f = _univIdAnswer = Module.AddFunction("rt.univ_id_answer", new LowSig([VK.I32, VK.I32], [VK.I32]));
            var e = new LowBuilder(f);
            int i = e.AddLocal(VK.I32), at = e.AddLocal(VK.I32);
            var done = e.Block(); var top = e.Loop();
            e.Get(i); e.Get(0); e.Load(LOp.I32Load, 0); e.Op(LOp.I32GeU); e.BrIf(done);
            e.Get(0); e.Get(i); e.I32(3); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Set(at);
            e.Get(at); e.Load(LOp.I32Load, 4); e.Get(1); e.Op(LOp.I32Eq);
            e.If(); e.Get(at); e.Load(LOp.I32Load, 8); e.Return(); e.End();
            e.Get(i); e.I32(1); e.Op(LOp.I32Add); e.Set(i);
            e.Br(top);
            e.End(); e.End();
            e.I32Addr(StringLiteral("Generics.Implements over a value type without a universal descriptor"));
            e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "Unsupported")));
            e.Unreachable();
            return f;
        }
    }

    void FillUnivImplements(Func<TypeDesc, int> final)
    {
        var vts = UnivValueTypesByFinal(final);
        foreach (var (gi, table) in _univImplements)
        {
            var w = new List<int> { vts.Count };
            foreach (var vt in vts) { w.Add(final(vt)); w.Add(vt.CanCastTo(((MetadataType)gi).MakeInstantiatedType(vt)) ? 1 : 0); }
            table.Bytes = WordBytes(w);
        }
    }

    /// <summary>The blob, when the ids are final (EmitTypeTables, after FillCanonInfo).</summary>
    internal void FillUnivInfo(Func<TypeDesc, int> final)
    {
        FillUnivImplements(final);
        if (_univInfo == null) return;
        if (s_traceUniv) Console.Error.WriteLine($"universal: {_univTemplates.Count} templates, {_univValueTypes.Count} value types, {UniversalAdapterCount} adapters");
        var w = new List<int>();
        var relocs = new List<(int, IAddress)>();
        var blob = _univInfo;
        w.Add(_typeIds.ContainsKey(_ctx.UniversalCanonType) ? final(_ctx.UniversalCanonType) : -1);
        var vts = UnivValueTypesByFinal(final);
        w.Add(vts.Count);
        int table = w.Count;
        foreach (var _ in vts) { w.Add(0); w.Add(0); }
        var defs = new List<TypeDesc>();
        var defSeen = new HashSet<TypeDesc>();
        foreach (var t in _univTemplates) if (_typeIds.ContainsKey(t.GetTypeDefinition()) && defSeen.Add(t.GetTypeDefinition())) defs.Add(t.GetTypeDefinition());
        w.Add(defs.Count);
        int defTable = w.Count;
        foreach (var _ in defs) for (int k = 0; k < 7; k++) w.Add(0);
        // (the descriptors: a Nullable's underlying one is written first, so its address is known)
        var descAt = new Dictionary<TypeDesc, int>();
        void Reloc(int wordIndex, int targetWord) { int t = 4 * targetWord; relocs.Add((4 * wordIndex, new LateAddr(() => blob.Address + t))); }
        int Desc(TypeDesc t)
        {
            if (descAt.TryGetValue(t, out int have)) return have;
            var dt = (DefType)t;
            int under = t.IsNullable && _typeIds.ContainsKey(t.Instantiation[0]) ? Desc(t.Instantiation[0]) : -1;
            var refs = new List<int>();
            RefOffsets(dt, 0, refs);
            refs.Sort();
            int at = w.Count;
            int flags = (t.IsNullable ? 4 : 0) | (t.IsEnum ? 8 : 0) | (refs.Count > 0 ? 2 : 0);
            w.Add(dt.InstanceFieldSize.AsInt); w.Add(Math.Max(1, dt.InstanceFieldAlignment.AsInt)); w.Add(flags);
            w.Add(final(t)); w.Add(t.IsNullable && _typeIds.ContainsKey(t.Instantiation[0]) ? final(t.Instantiation[0]) : final(t));
            w.Add(refs.Count); w.AddRange(refs);
            w.Add(0);
            if (under >= 0) Reloc(w.Count - 1, under);
            descAt[t] = at;
            return at;
        }
        for (int i = 0; i < vts.Count; i++)
        {
            int d = Desc(vts[i]);
            w[table + 2 * i] = final(vts[i]);
            Reloc(table + 2 * i + 1, d);
        }
        for (int i = 0; i < defs.Count; i++)
        {
            var def = (MetadataType)defs[i];
            TypeDesc? tmpl = null;
            foreach (var t in _univTemplates) if (t.GetTypeDefinition() == def) { tmpl = t; break; }
            if (tmpl == null) throw new InvalidOperationException($"{def}: no universal template");
            var fields = OwnInstanceFields(def);
            int at = w.Count;
            int written = 0;
            foreach (var f in fields)
            {
                var spec = new List<int>();
                if (!UnivExpr(f.FieldType, spec, final)) { spec.Clear(); spec.Add(4); } // (a type with no id: none, a TypeLoadException at run time)
                w.AddRange(spec);
                w.Add(f.FieldType.IsValueType || f.FieldType is GenericParameterDesc or SignatureVariable ? 0 : 1);
                written++;
            }
            // (the statics a made instance lays out for itself: DynLayout.StaticAddress, by UnivStaticIndex)
            int sat = w.Count, swritten = 0;
            foreach (var f in UnivStatics(def))
            {
                var spec = new List<int>();
                if (!UnivExpr(f.FieldType, spec, final)) { spec.Clear(); spec.Add(4); }
                w.AddRange(spec);
                w.Add(f.FieldType.IsValueType || f.FieldType is GenericParameterDesc or SignatureVariable ? 0 : 1);
                swritten++;
            }
            int e = defTable + 7 * i;
            w[e] = final(def); w[e + 1] = def.IsValueType ? 0 : UniversalHiddenOffset(tmpl) + 4; w[e + 2] = written;
            Reloc(e + 3, at);
            w[e + 4] = def.IsValueType ? 1 : 0;
            w[e + 5] = swritten; Reloc(e + 6, sat);
        }
        blob.Bytes = WordBytes(w);
        blob.Relocs = relocs;
    }

    // ---- IlCompiler.cs's hooks (declared in IlCompiler.cs): the implementations
    partial void UniversalInfoHook(LowBuilder e, ref bool done) { e.I32Addr(UnivInfoTable); done = true; }
    partial void IsUniversalTemplateHook(TypeDesc t, ref bool yes) => yes |= IlContext.IsUniversalTemplate(t);
    partial void UniversalDestroyHook(LowBuilder e, TypeDesc x, ref bool done) => done |= TryUniversalDestroy(e, x);
    partial void UniversalRetainFieldsHook(LowBuilder e, TypeDesc x, int tid, int finalId, ref bool done) => done |= TryUniversalRetainFields(e, x, tid, finalId);
    partial void FillUnivInfoHook(Func<TypeDesc, int> final) => FillUnivInfo(final);
    partial void RequestUniversalCasesHook(MethodDesc slot, ref bool any) { if (RequestUniversalCases(slot)) any = true; }
    // (Lower/Groups.cs's hooks: a universal template's arena functions are written from its run-time layout)
    partial void UniversalArenaHook(int kind, LowBuilder e, TypeDesc x, IGroupFacts g, ref bool done) => done |= TryUniversalArena(kind, e, x, g);
    static partial void UniversalTemplateHook(TypeDesc x, ref bool isTemplate) => isTemplate |= IlContext.IsUniversalTemplate(x);
}

/// <summary>Universal lowering: the operations of a universal template's body whose values
/// are universal (Kinds.IsUniversal), lowered over the value's descriptor. Reached through The hook in EmitOp.</summary>
sealed partial class FunctionLowering
{
    // A universal method (an instance or static method of a universal template) learns its type argument's descriptor once at entry (from
    // `this`'s exact type, or the context global for a static method) and keeps it, its size and its storage size in locals. Each universal
    // value's frame slot holds the address of its storage, made at entry below the fixed frame (UniversalFrame), so a catch that puts the
    // stack pointer back to the frame base keeps it. Dictionaries replace the entry lookup by a slot load.
    // (the hooks are declared in FunctionLowering.cs and FunctionLowering.Threads.cs, where they are called)

    readonly List<int> _univSlots = [];
    int _univDesc = -1, _univSize = -1;

    /// <summary>The universal template whose method this is (null: not universal code).</summary>
    TypeDesc? UniversalOwner =>
        IlContext.IsUniversalTemplate(_body.Method.OwningType) ? _body.Method.OwningType
        // (the reflection adapter, 2.2.3: the thunk of an instance method of a universal template unboxes the arguments into universal values, its
        // target's exact type gives the descriptor)
        : _body.Method is ReflectionThunk { What: ReflectionThunk.Kind.Method, Ctor: { Signature.IsStatic: false } rm } && IlContext.IsUniversalTemplate(rm.OwningType) ? rm.OwningType
        : null;

    partial void UniversalSlot(int at, TypeDesc t) => _univSlots.Add(at);

    /// <summary>The descriptor of a universal type of this method on the stack (first slice: the template's one universal argument).</summary>
    internal void PushUniversalDescriptor(TypeDesc t) => PushUnivDesc(t);

    void PushUnivDesc(TypeDesc t)
    {
        // (a method UniversalTrap made unreachable past its entry: the rest compiles over a null descriptor)
        if (_univTrapped) { E.I32(0); return; }
        if (_univDesc < 0) throw new NotSupportedException($"{_body.Method}: a universal value of {t} outside universal code");
        if (t != t.Context.UniversalCanonType) throw new NotSupportedException($"{_body.Method}: a universal value of {t} (only a type argument itself is lowered yet)");
        E.Get(_univDesc);
    }

    bool _univTrapped;

    /// <summary>The body is not lowered as universal code: UniversalTrap made it throw at entry, and Run lowers nothing after (the rest may hold
    /// operations no lowering of a universal value has, which would stop the compiler).</summary>
    internal bool UniversalBodySkipped => _univTrapped;

    /// <summary>The gate: a universal template's body is lowered only if universal lowering handles every node of it. The first
    /// operation it refuses (a reason, for the method's PlatformNotSupportedException), or null. A vector of the universal type itself (its
    /// element's access, address or creation) is made by the universal array code (Lower/UniversalArrays.cs, Boundary/DynArrays.cs); an array whose element is only built over it (a U[][] element, a U[,], a Pair&lt;U&gt;[]) is refused.</summary>
    string? UniversalRefusal(TypeDesc u)
    {
        bool Made(TypeDesc? e) => e == u;
        bool UnivArray(TypeDesc? t) => t is ArrayType at && Kinds.IsUniversal(at.ElementType) && !(at.IsSzArray && Made(at.ElementType));
        foreach (var b in _body.Blocks)
            foreach (var n in b.Code)
                switch (n.Op)
                {
                    case Opc.LdElem or Opc.StElem or Opc.LdElemA when n.A.Count > 0 && UnivArray(n.A[0].Type) || n.X is TypeDesc xt && Kinds.IsUniversal(xt) && !Made(xt):
                        return "an element of an array of a type argument (universal arrays are not made yet)";
                    case Opc.NewArr when UnivArray(n.Type):
                        return "a new array of a type argument (universal arrays are not made yet)";
                    // (a field of another type made over the argument, Thrower<KeyValuePair<T,int>>.V: its offset is known at run time only, and
                    // only a universal template's own fields are laid out by DynLayout)
                    case Opc.LdFld or Opc.StFld or Opc.LdFldA when n.X is FieldDesc f && !f.IsStatic && !UniversalField(f) && f.Offset.IsIndeterminate:
                        return "a field of a type made over a type argument";
                    // (an object of another class made over the argument whose size is known at run time only, Thrower<KeyValuePair<T,int>>)
                    case Opc.NewObj when n.X is MethodDesc c && IlContext.UnmadeUniversalClass(c.OwningType):
                        return "an object of a type made over a type argument";
                    // (a generic virtual method over the argument: its targets' method-level contexts are not made by the dispatch)
                    case Opc.Call when (CallKind)n.Sub != CallKind.Direct && n.X is MethodDesc { HasInstantiation: true } gm && IlCompiler.AnyUniversalArgument(gm):
                        return "a generic virtual method over a type argument";
                }
        return null;
    }

    /// <summary>Universal code this lowering cannot make yet: the method throws PlatformNotSupportedException at entry (DynTypes.Unsupported,
    /// as shared code's other unsupported operations do), the rest compiles but is never reached.</summary>
    void UniversalTrap(string what)
    {
        _univTrapped = true;
        _univDesc = E.AddLocal(VK.I32); _univSize = E.AddLocal(VK.I32);
        E.I32Addr(C.StringLiteral(what));
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynTypes", "Unsupported")));
        E.Unreachable();
    }

    partial void UniversalType(TypeDesc t, ref bool universal) => universal = Kinds.IsUniversal(t);

    partial void UniversalSize(TypeDesc t, ref bool done) { PushUnivDesc(t); E.Drop(); E.Get(_univSize); done = true; }

    partial void UniversalCounts(TypeDesc t, bool retain, ref bool done)
    {
        // (the address is on the stack: each reference of the value retained or released, as rt.retain_struct / rt.release_struct do; a value
        // with no references (the descriptor's flags) makes no call)
        int a = E.AddLocal(VK.I32);
        E.Set(a);
        PushUnivDesc(t); E.Load(LOp.I32Load, 8); E.I32(IlCompiler.DescFRef | IlCompiler.DescFHasRefs); E.Op(LOp.I32And);
        E.If();
        // (a build with cycle groups: a release is a store of null through each reference's address, which may be an Inside slot)
        if (!retain && C.Groups.Any) { E.Get(a); E.I32(0); PushUnivDesc(t); E.I32(1); E.Call(C.UnivLinkedFn(2)); }
        else
        {
            E.Get(a); PushUnivDesc(t);
            E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", retain ? "RetainAt" : "ReleaseAt")));
        }
        E.End();
        done = true;
    }

    /// <summary>Threads (FunctionLowering.Threads.cs): a universal value stored into (kind 0, 1 moved) or read from (2) memory another thread may
    /// use, dst and src on the stack: the descriptor's locked helper.</summary>
    partial void UniversalLocked(TypeDesc t, int kind, ref bool done)
    {
        if (!Kinds.IsUniversal(t)) return;
        PushUnivDesc(t);
        E.Call(C.UnivStructLockedFn(kind));
        done = true;
    }

    /// <summary>A generic method over one type argument, __UniversalCanon itself, of an owner with no shared argument (Array.Empty&lt;U&gt;,
    /// ThrowHelper.IfNullAndNullsAreIllegalThenThrow&lt;U&gt;): universal code whose descriptor comes from its own instantiation, the record
    /// DynTypes.MethodContext made that its caller (universal code, PushContextValue) left in the context global.</summary>
    bool UniversalMethodLevel =>
        _body.Method is not ReflectionThunk && _body.Method.HasInstantiation && !_body.Method.IsGenericMethodDefinition
        && _body.Method.Instantiation.Length == 1 && _body.Method.Instantiation[0] == _body.Method.Context.UniversalCanonType
        && !_body.Method.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any);

    partial void UniversalFrame()
    {
        var owner = UniversalOwner;
        if (owner == null && UniversalMethodLevel)
        {
            UniversalMethodFrame();
            return;
        }
        if (owner == null)
        {
            // (and a generic method over several arguments, one universal, of an owner with none (Unsafe.BitCast<U,short>, which universal code
            // calls, Array.IndexOf<U>): no descriptor reaches it, so a universal value in it is outside universal code too)
            if (_univSlots.Count > 0 || _body.Method.HasInstantiation && IlCompiler.AnyUniversalArgument(_body.Method) && UsesUniversalValues())
                UniversalTrap("universal values outside universal code");
            return;
        }
        // (a generic method of a universal template over a type argument of its own: two universal levels, both __UniversalCanon here, which one
        // descriptor would mix up when the body holds a universal value; its lookups are runtime-determined and keep them apart)
        if (_body.Method is not ReflectionThunk && _body.Method.HasInstantiation && IlCompiler.AnyUniversalArgument(_body.Method) && UsesUniversalValues())
        {
            UniversalTrap("a generic method over a type argument of a universal template");
            return;
        }
        int arity = 0, k = -1;
        for (int i = 0; i < owner.Instantiation.Length; i++)
            if (owner.Instantiation[i] == owner.Context.UniversalCanonType) { arity++; if (k < 0) k = i; }
        if (arity != 1) { UniversalTrap("a universal template of several universal arguments"); return; }
        var u = owner.Context.UniversalCanonType;
        if (UniversalGate(u)) return;
        var def = owner.GetTypeDefinition();
        C.Reflectable(def);
        _univDesc = E.AddLocal(VK.I32); _univSize = E.AddLocal(VK.I32);
        bool isStatic = _body.Method.Signature.IsStatic && _body.Method is not ReflectionThunk;
        if (owner.IsValueType)
        {
            // (a universal struct's method: its context is the global's; `this` is the value's address)
            PushEntryContext(); E.Tid(C.TypeId(def)); E.I32(k); E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "ArgDescOfId")));
            E.Set(_univDesc);
        }
        else
        {
            // (the exact instance: `this`'s hidden word for an instance method (a reflection thunk's target, its first argument), the context
            // global for a static one; its made layout, which holds the argument's descriptor and the fields' offsets, comes from this thread's
            // last one for the template (two globals: a wasm global is the thread's own) or from DynLayout.CtxLayout)
            if (C.Groups.Any) C.RequestUniversalArena();
            var (ge, gl) = C.UnivCtxGlobals(owner);
            _univExact = E.AddLocal(VK.I32); _univLay = E.AddLocal(VK.I32);
            if (isStatic)
            {
                // (a static generic method's context is the record of its instantiation, whose first word is the instance it runs for:
                // PushContextValue)
                PushEntryContext();
                if (_body.Method.HasInstantiation) E.Load(LOp.I32Load);
            }
            else { E.Get(0); E.Load(LOp.I32Load, IlContext.HiddenIdOffset((DefType)owner)); }
            E.Set(_univExact);
            E.Get(_univExact); E.GGet(ge); E.Op(LOp.I32Ne);
            E.If();
            E.Get(_univExact); E.Tid(C.TypeId(def)); E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "CtxLayout"))); E.GSet(gl);
            E.Get(_univExact); E.GSet(ge);
            E.End();
            E.GGet(gl); E.Set(_univLay);
            _univFieldCount = IlCompiler.OwnInstanceFields(def).Count;
            E.Get(_univLay); E.Load(LOp.I32Load, 16 + 8 * _univFieldCount + 4 + 4 * k); E.Set(_univDesc);
        }
        E.Get(_univDesc); E.Load(LOp.I32Load); E.Set(_univSize);
        UniversalStorage();
    }

    /// <summary>The universal values' storage, below the fixed frame (the descriptor and its size are in their locals).</summary>
    void UniversalStorage()
    {
        if (_univSlots.Count == 0) return;
        // (the frame moves down by the universal storage, n slots of the size rounded to 8: [fb, fb+frame) fixed, then the values)
        int step = E.AddLocal(VK.I32), total = E.AddLocal(VK.I32);
        E.Get(_univSize); E.I32(7); E.Op(LOp.I32Add); E.I32(-8); E.Op(LOp.I32And); E.Set(step);
        E.Get(step); E.I32(_univSlots.Count); E.Op(LOp.I32Mul); E.Set(total);
        E.Get(_fb); E.Get(total); E.Op(LOp.I32Sub); E.Tee(_fb); E.GSet(C.StackPointer);
        E.Get(_fb); E.I32(0); E.I32(_frameSize); E.Get(total); E.Op(LOp.I32Add); E.Emit(LOp.MemoryFill);
        for (int i = 0; i < _univSlots.Count; i++)
        {
            E.Get(_fb);
            E.Get(_fb); E.I32(_frameSize); E.Op(LOp.I32Add); if (i > 0) { E.Get(step); E.I32(i); E.Op(LOp.I32Mul); E.Op(LOp.I32Add); }
            E.Store(LOp.I32Store, _univSlots[i]);
        }
    }

    /// <summary>The context global as the method found it at entry: PrepareRdLookups' copy, made before its lookups call out, when it made one
    /// (with no lookup there is no call before this one).</summary>
    void PushEntryContext() { if (_rdCtx >= 0) E.Get(_rdCtx); else E.GGet(C.CanonCtxGlobal()); }

    /// <summary>The body holds a value, an address or a type operand of a universal type.</summary>
    bool UsesUniversalValues()
    {
        if (_univSlots.Count > 0) return true;
        static bool U(TypeDesc? t)
        {
            while (t is ByRefType or PointerType) t = ((ParameterizedType)t).ParameterType;
            return t != null && Kinds.IsUniversal(t);
        }
        foreach (var b in _body.Blocks)
        {
            foreach (var n in b.Phis) if (U(n.Type)) return true;
            foreach (var n in b.Code) if (U(n.Type) || n.X is TypeDesc xt && U(xt)) return true;
        }
        foreach (var v in _body.Vars) if (U(v.Type)) return true;
        return false;
    }

    /// <summary>The gate of a universal body (the template's or a method-level one): true, the method traps at entry.</summary>
    bool UniversalGate(TypeDesc u)
    {
        // (a value whose type holds the argument inside another type (KeyValuePair<T,int>, T?) needs that type's made descriptor: not yet)
        // (an address or a pointer of one too: ldflda of a KeyValuePair<T,int> field; and a node's type operand, initobj or sizeof of one)
        bool Inner(TypeDesc? nt)
        {
            while (nt is ByRefType or PointerType) nt = ((ParameterizedType)nt).ParameterType;
            return nt != null && nt != u && Kinds.IsUniversal(nt);
        }
        bool inner = false;
        foreach (var b in _body.Blocks)
        {
            foreach (var n in b.Phis) if (Inner(n.Type)) inner = true;
            foreach (var n in b.Code) if (Inner(n.Type) || n.X is TypeDesc xt && Inner(xt)) inner = true;
        }
        foreach (var v in _body.Vars) if (Inner(v.Type)) inner = true;
        if (inner)
        {
            UniversalTrap("a value of a type made over a type argument");
            return true;
        }
        if (UniversalRefusal(u) is { } refused) { UniversalTrap(refused); return true; }
        return false;
    }

    /// <summary>The entry of a method-level universal method (UniversalMethodLevel): the record its caller left in the context global, read by
    /// PrepareRdLookups into _rdCtx before any call of the entry (DescOf below may call out, and so may the lookups PrepareRdLookups makes), holds
    /// its one type argument's exact id at +8 (DynTypes.MethodContext: owner, count, three ids, the next link); its descriptor is DescOf's. The
    /// owner is exact: its fields and statics are lowered as any type's. A nested call of M2&lt;U&gt; is a runtime-determined call as in a
    /// template's body: PushContextValue's id of U is LookupGM's from the same record.</summary>
    void UniversalMethodFrame()
    {
        var u = _body.Method.Context.UniversalCanonType;
        if (UniversalGate(u)) return;
        if (_rdCtx < 0) throw new NotSupportedException($"{_body.Method}: a method-level universal method whose context record was not read at entry");
        _univDesc = E.AddLocal(VK.I32); _univSize = E.AddLocal(VK.I32);
        E.Get(_rdCtx); E.Load(LOp.I32Load, 8);
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "DescOf")));
        E.Set(_univDesc);
        E.Get(_univDesc); E.Load(LOp.I32Load); E.Set(_univSize);
        UniversalStorage();
    }

    /// <summary>An instance field of a universal template (its offset is the made type's run-time layout's).</summary>
    static bool UniversalField(FieldDesc f) => !f.IsStatic && IlContext.IsUniversalTemplate(f.OwningType);

    /// <summary>A static of a universal template (its instance's own, laid out at run time); a thread static traps (not yet).</summary>
    static bool UniversalStatic(FieldDesc f) => f.IsStatic && !f.IsLiteral && !f.HasRva && IlContext.IsUniversalTemplate(f.OwningType);

    /// <summary>The address of a universal template's static for the instance the code names (its own: the method's exact type; another
    /// template's: the runtime-determined lookup) on the stack; false: the method traps.</summary>
    bool UnivStaticAddr(FNode n, FieldDesc f)
    {
        if (f.IsThreadStatic) { UniversalTrap("a thread static of a universal template"); return false; }
        C.NoteStaticOwnerTemplate(f.OwningType);
        if (f.OwningType == UniversalOwner && _univExact >= 0) E.Get(_univExact);
        else if (RdTypeOf(n) is { } owner) E.Get(RdTid(n, owner));
        else { UniversalTrap("a static of another universal instance"); return false; }
        E.I32(IlCompiler.UnivStaticIndex(f));
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "StaticAddress")));
        return true;
    }

    /// <summary>A field's index among its definition's instance fields (DynLayout's order).</summary>
    internal static int UnivFieldIndex(FieldDesc f)
    {
        var typical = f.GetTypicalFieldDefinition();
        int i = 0;
        foreach (var x in ((MetadataType)typical.OwningType).GetFields())
        {
            if (x.IsStatic) continue;
            if (x == typical) return i;
            i++;
        }
        throw new InvalidOperationException($"{f}: not an instance field of its type");
    }

    /// <summary>The address of a universal template's field of the object on the stack.</summary>
    int _univExact = -1, _univLay = -1, _univFieldCount;

    void UnivFieldAddr(FieldDesc f)
    {
        var def = f.OwningType.GetTypeDefinition();
        C.Reflectable(def);
        if (_univLay >= 0 && UniversalOwner is { } owner && f.OwningType == owner)
        {
            // (an object of the method's own exact type, the usual case: the offset from the layout the entry holds; any other, DynLayout's)
            int o = E.AddLocal(VK.I32);
            E.Set(o);
            E.Get(o); E.Load(LOp.I32Load, IlContext.HiddenIdOffset((DefType)owner)); E.Get(_univExact); E.Op(LOp.I32Eq);
            E.If(VK.I32);
            E.Get(o); E.Get(_univLay); E.Load(LOp.I32Load, 16 + 4 * UnivFieldIndex(f)); E.Op(LOp.I32Add);
            E.Else();
            E.Get(o); E.Tid(C.TypeId(def)); E.I32(UnivFieldIndex(f));
            E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "FieldAddress")));
            E.End();
            return;
        }
        E.Tid(C.TypeId(def)); E.I32(UnivFieldIndex(f));
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "FieldAddress")));
    }

    /// <summary>FunctionLowering's StoreStruct (The hook): in a build with cycle groups, a universal value with references is stored as
    /// UnivLinkedFn stores it (where it lands is known at run time only, so every store asks).</summary>
    partial void UniversalStore(int dst, FNode v, TypeDesc t, bool moved, FNode site, ref bool done)
    {
        if (!Kinds.IsUniversal(t) || !C.Groups.Any) return;
        PushUnivDesc(t); E.Load(LOp.I32Load, 8); E.I32(IlCompiler.DescFRef | IlCompiler.DescFHasRefs); E.Op(LOp.I32And);
        E.If();
        E.Get(dst); Get(v); PushUnivDesc(t); E.I32(OldReleased(site) ? 1 : 0); E.Call(C.UnivLinkedFn(moved ? 1 : 0));
        E.Else();
        E.Get(dst); Get(v); PushUnivDesc(t); E.Load(LOp.I32Load, 0); E.Emit(LOp.MemoryCopy);
        E.End();
        if (moved) Clear(v);
        done = true;
    }

    partial void LowerUniversal(FNode n, ref bool done)
    {
        switch (n.Op)
        {
            case Opc.LdFld when n.X is FieldDesc f && UniversalField(f):
            {
                Get(n.A[0]);
                if (n.A[0].Kind == VK.Ref && !NonNullAccess(n)) E.Call(C.Rt.NonNull);
                UnivFieldAddr(f);
                if (n.Kind == VK.Struct) LoadStruct(n); else { LoadCounted(f.FieldType, 0, n); Set(n); }
                done = true;
                return;
            }
            case Opc.StFld when n.X is FieldDesc f && UniversalField(f):
            {
                int addr = E.AddLocal(VK.I32);
                Get(n.A[0]);
                if (n.A[0].Kind == VK.Ref && !NonNullAccess(n)) E.Call(C.Rt.NonNull);
                UnivFieldAddr(f);
                E.Set(addr);
                StoreAt(addr, 0, n.A[1], f.FieldType, (n.Moves & 2) != 0, n);
                MovedOut(n);
                done = true;
                return;
            }
            case Opc.LdSFld or Opc.StSFld or Opc.LdSFldA when n.X is FieldDesc sf && UniversalStatic(sf):
            {
                int addr = E.AddLocal(VK.I32);
                if (!UnivStaticAddr(n, sf)) { done = true; return; }
                E.Set(addr);
                if (n.Op == Opc.LdSFldA) { E.Get(addr); Set(n); }
                else if (n.Op == Opc.LdSFld) { E.Get(addr); if (n.Kind == VK.Struct) LoadStruct(n); else { LoadCounted(sf.FieldType, 0, n); Set(n); } }
                else { StoreAt(addr, 0, n.A[0], sf.FieldType, (n.Moves & 1) != 0, n); MovedOut(n); }
                done = true;
                return;
            }
            case Opc.LdFldA when n.X is FieldDesc f && UniversalField(f):
            {
                Get(n.A[0]);
                if (n.A[0].Kind == VK.Ref && !NonNullAccess(n)) E.Call(C.Rt.NonNull);
                UnivFieldAddr(f);
                Set(n);
                done = true;
                return;
            }
            case Opc.Box when n.X is TypeDesc bt && Kinds.IsUniversal(bt):
            {
                // (rt.univ_box: a reference type's value is its object, a Nullable's its value's box or null, any other value a new box of its
                // boxed id; the copy's counts are the value's own when it moves here, made anew otherwise)
                if (_frameObj.ContainsKey(n)) throw new NotSupportedException($"{_body.Method}: a frame-kept box of a universal value");
                bool moved = (n.Moves & 1) != 0;
                Get(n.A[0]); PushUnivDesc(bt); E.I32(moved ? 0 : 1);
                E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "BoxValue")));
                Set(n);
                if (moved) Clear(n.A[0]);
                done = true;
                return;
            }
            case Opc.UnboxAny when n.X is TypeDesc ut && Kinds.IsUniversal(ut):
            {
                // (rt.univ_unbox: .NET's exceptions; the copy counts as the plan says a load does)
                Get(n.A[0]); Get(n); PushUnivDesc(ut); E.I32(0);
                E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynLayout", "UnboxValue")));
                if (LoadRetains(n)) { Rc(n, LoadCategory(n)); Get(n); StructCounts(ut, true); }
                done = true;
                return;
            }
            case Opc.TypeOf when n.X is TypeDesc tt && tt == tt.Context.UniversalCanonType && _univDesc >= 0:
                // (typeof(T): the descriptor's exact type; TypeId slot replaces it)
                PushUnivDesc(tt); E.Load(LOp.I32Load, 12); E.Call(C.FunctionFor(C.CoreMethod("System", "Type", "FromId"))); Set(n); done = true; return;
            case Opc.SizeOf when n.X is TypeDesc st && Kinds.IsUniversal(st):
                PushUnivDesc(st); E.Load(LOp.I32Load); Set(n); done = true; return;
        }
    }
}
