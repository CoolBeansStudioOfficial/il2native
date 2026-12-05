#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using Il2Wasm.IL.Memory;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

/// <summary>
/// Universal canonical code (docs/design/SHIFT-4.md 2.2), the compiler's half of the run-time layout: the descriptor table and the
/// field specs of the universal definitions that Boundary/DynLayout.cs reads (DynLayout.Info). CoreRT kept these facts per type in its
/// native layout (NativeLayoutVertexNode's GC layout and field layout vertices, MIT); here they are one blob made when the ids are final.
///
/// Blob: [__UniversalCanon's id, descriptor count n, n × (type id, descriptor address) ascending by id, definition count m,
/// m × (definition id, fixed base, field count, field blob address, flags)], then the descriptors and the field blobs. A descriptor is
/// DynLayout's record: [size, align, flags, type id, boxed id, reference count k, k offsets, a Nullable's underlying descriptor or 0].
/// </summary>
public sealed partial class IlCompiler
{
    static readonly bool s_traceUniv = Environment.GetEnvironmentVariable("IL2WASM_TRACE_UNIVERSAL") == "1";
    readonly List<TypeDesc> _univTemplates = [];
    readonly HashSet<TypeDesc> _univTemplateSet = [];
    readonly List<TypeDesc> _univValueTypes = [];
    readonly HashSet<TypeDesc> _univValueSet = [];
    Blob? _univInfo;

    /// <summary>The universal templates made (Lower/OpenGenerics.cs).</summary>
    internal IReadOnlyList<TypeDesc> UniversalTemplates => _univTemplates;

    /// <summary>DynLayout.Info's blob (made when universal code first needs it; filled by FillUnivInfo).</summary>
    internal Blob UnivInfoTable => _univInfo ??= DataBlob(new byte[8], 4);

    readonly Dictionary<TypeDesc, (WasmGlobal, WasmGlobal)> _univCtx = new();

    /// <summary>A universal template's context cache: the exact id its thread's last universal method ran for, and that id's made layout.</summary>
    internal (WasmGlobal Exact, WasmGlobal Layout) UnivCtxGlobals(TypeDesc template)
    {
        if (_univCtx.TryGetValue(template, out var g)) return g;
        g = (new WasmGlobal("univ.exact " + template, ValType.I32, true, -1), new WasmGlobal("univ.layout " + template, ValType.I32, true, 0));
        Module.Globals.Add(g.Item1); Module.Globals.Add(g.Item2);
        _univCtx[template] = g;
        return g;
    }

    readonly WasmFunction?[] _univLocked = new WasmFunction?[3];

    /// <summary>Threads.cs's rt.store_struct_locked / rt.store_struct_moved / rt.load_struct_locked over a descriptor: (dst, src, desc). A
    /// store exchanges each reference under its place's lock (rt.store_ref; counted first unless kind 1 moves it in; the old one released)
    /// and copies the bytes between them; a load copies the bytes, then reads each reference again under its lock, counted (rt.load_retain).
    /// The descriptor's reference offsets are ascending.</summary>
    internal WasmFunction UnivStructLockedFn(int kind)
    {
        if (_univLocked[kind] is { } have) return have;
        var f = Module.AddFunction(kind == 2 ? "rt.univ_load_locked" : kind == 1 ? "rt.univ_store_moved" : "rt.univ_store_locked", new FuncType([ValType.I32, ValType.I32, ValType.I32], []));
        _univLocked[kind] = f;
        var e = new Emitter(f);
        int n = e.AddLocal(ValType.I32), i = e.AddLocal(ValType.I32), off = e.AddLocal(ValType.I32), at = e.AddLocal(ValType.I32);
        e.Get(2); e.Load(WOp.I32Load, DescRefCount); e.Set(n);
        void Copy(int from, int to)
        {
            // memcpy(dst + from, src + from, to - from) when to > from
            e.Get(to); e.Get(from); e.Op(WOp.I32GtS);
            e.If();
            e.Get(0); e.Get(from); e.Op(WOp.I32Add); e.Get(1); e.Get(from); e.Op(WOp.I32Add); e.Get(to); e.Get(from); e.Op(WOp.I32Sub); e.Emit(WOp.MemoryCopy);
            e.End();
        }
        if (kind == 2) { e.Get(0); e.Get(1); e.Get(2); e.Load(WOp.I32Load, 0); e.Emit(WOp.MemoryCopy); }
        var done = e.Block(); var top = e.Loop();
        e.Get(i); e.Get(n); e.Op(WOp.I32GeU); e.BrIf(done);
        e.Get(2); e.Get(i); e.I32(2); e.Op(WOp.I32Shl); e.Op(WOp.I32Add); e.Load(WOp.I32Load, DescRefs); e.Set(off);
        if (kind == 2)
        {
            e.Get(0); e.Get(off); e.Op(WOp.I32Add);
            e.Get(1); e.Get(off); e.Op(WOp.I32Add); e.Call(LoadRetainFn);
            e.Store(WOp.I32Store);
        }
        else
        {
            Copy(at, off);
            e.Get(0); e.Get(off); e.Op(WOp.I32Add);
            e.Get(1); e.Get(off); e.Op(WOp.I32Add); e.Load(WOp.I32Load); if (kind == 0) e.Call(Rt.Retain);
            e.Call(StoreRefFn); e.Call(Rt.Release);
            e.Get(off); e.I32(4); e.Op(WOp.I32Add); e.Set(at);
        }
        e.Get(i); e.I32(1); e.Op(WOp.I32Add); e.Set(i);
        e.Br(top);
        e.End(); e.End();
        if (kind != 2) { int size = e.AddLocal(ValType.I32); e.Get(2); e.Load(WOp.I32Load, 0); e.Set(size); Copy(at, size); }
        return f;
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
        if (!t.IsValueType) { FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "ReleaseFields")); FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "InstanceSize")); FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "RetainFields")); }
        TypeId(t); Reflectable(t); TypeId(t.GetTypeDefinition()); Reflectable(t.GetTypeDefinition());
        TypeId(_ctx.UniversalCanonType); Reflectable(_ctx.UniversalCanonType);
        // (every primitive, and every value type the program has a Type object of: what a MakeGenericType over a found type can name)
        foreach (var wk in s_primitives) NoteUniversalValue(_ctx.GetWellKnownType(wk));
        foreach (var vt in Facts.TypeObjects.ToList()) NoteUniversalValue(vt);
        // (the field types of the definition that are concrete: their ids, and the definitions of the instances over the parameters)
        foreach (var f in ((MetadataType)t.GetTypeDefinition()).GetFields())
            if (!f.IsStatic) NoteFieldType(f.FieldType);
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
            case MetadataType { HasInstantiation: true } mt when mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || Enumerable.Range(0, mt.Instantiation.Length).Any(i => mt.Instantiation[i].IsGenericParameter):
                NoteSpecDef(mt.GetTypeDefinition());
                foreach (var a in mt.Instantiation) NoteFieldType(a);
                return;
            default:
                if (ft.IsValueType) NoteUniversalValue(ft); else TypeId(ft);
                return;
        }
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
        var inst = t.GetFields().Where(f => !f.IsStatic).ToList();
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

    static bool HasParam(TypeDesc t) => t switch
    {
        GenericParameterDesc or SignatureVariable => true,
        ParameterizedType pt => HasParam(pt.ParameterType),
        MetadataType { HasInstantiation: true } mt => Enumerable.Range(0, mt.Instantiation.Length).Any(i => HasParam(mt.Instantiation[i])),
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

    /// <summary>The destroy of a universal template's object (shift 6's destroy writer calls it; true: done): its fields' references released through
    /// the made type's layout, then the object and its size on the stack for the free, as the destroy of an exact type leaves them.</summary>
    internal bool TryUniversalDestroy(Emitter e, TypeDesc x)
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
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(WOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
            }
        }
        int ho = IlContext.HiddenIdOffset((DefType)x);
        e.Get(0); e.Get(0); e.Load(WOp.I32Load, ho); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "ReleaseFields")));
        e.Get(0); e.Get(0); e.Load(WOp.I32Load, ho); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "InstanceSize")));
        return true;
    }

    /// <summary>The retain of every field of a universal template's object (the case of shift 6's field-retain writer for the type; true: done).</summary>
    internal bool TryUniversalRetainFields(Emitter e, TypeDesc x, int tid, int finalId)
    {
        if (!IlContext.IsUniversalTemplate(x) || x.IsValueType) return false;
        int ho = IlContext.HiddenIdOffset((DefType)x);
        e.Get(tid); e.I32(finalId); e.Op(WOp.I32Eq); e.If();
        // (the fields of its bases whose layout is the compiler's)
        for (var b = x.BaseType; b != null && !b.IsObject; b = b.BaseType)
        {
            if (IlContext.HasUniversal(b)) continue;
            foreach (var fd in b.GetFields())
            {
                if (fd.IsStatic || !Kinds.Counted(fd.FieldType)) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) { e.Get(0); e.Load(WOp.I32Load, IlContext.FieldOffset(fd)); e.Call(Rt.Retain); e.Op(WOp.Drop); }
                else { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(WOp.I32Add); e.Call(Rt.RetainStruct(fd.FieldType)); }
            }
        }
        e.Get(0); e.Get(0); e.Load(WOp.I32Load, ho); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "RetainFields")));
        e.Op(WOp.Return); e.End();
        return true;
    }

    /// <summary>The bytes an object of a universal template's made instance takes, for an allocation (the exact id in the local); false: not universal.</summary>
    internal bool PushUniversalInstanceSize(Emitter e, TypeDesc t, int exactLocal)
    {
        if (!IlContext.IsUniversalTemplate(t) || t.IsValueType) return false;
        e.Get(exactLocal); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynLayout", "InstanceSize")));
        return true;
    }

    /// <summary>The blob, when the ids are final (EmitTypeTables, after FillCanonInfo).</summary>
    internal void FillUnivInfo(Func<TypeDesc, int> final)
    {
        if (_univInfo == null) return;
        var w = new List<int>();
        var relocs = new List<(int, IAddress)>();
        var blob = _univInfo;
        w.Add(_typeIds.ContainsKey(_ctx.UniversalCanonType) ? final(_ctx.UniversalCanonType) : -1);
        var vts = _univValueTypes.Where(_typeIds.ContainsKey).OrderBy(final).ToList();
        w.Add(vts.Count);
        int table = w.Count;
        foreach (var _ in vts) { w.Add(0); w.Add(0); }
        var defs = _univTemplates.Where(t => _typeIds.ContainsKey(t.GetTypeDefinition())).Select(t => t.GetTypeDefinition()).Distinct().ToList();
        w.Add(defs.Count);
        int defTable = w.Count;
        foreach (var _ in defs) for (int k = 0; k < 5; k++) w.Add(0);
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
            var tmpl = _univTemplates.First(t => t.GetTypeDefinition() == def);
            var fields = def.GetFields().Where(f => !f.IsStatic).ToList();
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
            int e = defTable + 5 * i;
            w[e] = final(def); w[e + 1] = def.IsValueType ? 0 : UniversalHiddenOffset(tmpl) + 4; w[e + 2] = written;
            Reloc(e + 3, at);
            w[e + 4] = def.IsValueType ? 1 : 0;
        }
        blob.Bytes = [.. w.SelectMany(BitConverter.GetBytes)];
        blob.Relocs = relocs;
    }
}

/// <summary>Universal lowering (docs/design/SHIFT-4.md 2.2 operations table): the operations of a universal template's body whose values
/// are universal (Kinds.IsUniversal), lowered over the value's descriptor. Reached through shift 1's hook in EmitOp.</summary>
sealed partial class FunctionLowering
{
    // A universal method (an instance or static method of a universal template) learns its type argument's descriptor once at entry (from
    // `this`'s exact type, or the context global for a static method) and keeps it, its size and its storage size in locals. Each universal
    // value's frame slot holds the address of its storage, made at entry below the fixed frame (UniversalFrame), so a catch that puts the
    // stack pointer back to the frame base keeps it. Piece A's dictionaries replace the entry lookup by a slot load.
    // ---- the hooks' defining declarations, until shift 1's FunctionLowering.cs and shift 3's FunctionLowering.Threads.cs carry them
    // (coord/shift-4-univ 23:18 items 5 and 6; impl-1-parallel and impl-3-counts b0da651 land them): delete this block when they merge.
    // Without those files' calls the implementations below are never reached.
    partial void LowerUniversal(Node n, ref bool done);
    partial void UniversalType(TypeDesc t, ref bool universal);
    partial void UniversalSize(TypeDesc t, ref bool done);
    partial void UniversalCounts(TypeDesc t, bool retain, ref bool done);
    partial void UniversalSlot(int at, TypeDesc t);
    partial void UniversalFrame();
    partial void UniversalLocked(TypeDesc t, int kind, ref bool done);
    // ---- end of the block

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

    /// <summary>The descriptor of a universal type of this method on the stack (piece B's first slice: the template's one universal argument).</summary>
    void PushUnivDesc(TypeDesc t)
    {
        // (a method UniversalTrap made unreachable past its entry: the rest compiles over a null descriptor)
        if (_univTrapped) { E.I32(0); return; }
        if (_univDesc < 0) throw new NotSupportedException($"{_body.Method}: a universal value of {t} outside universal code");
        if (t != t.Context.UniversalCanonType) throw new NotSupportedException($"{_body.Method}: a universal value of {t} (only a type argument itself is lowered yet)");
        E.Get(_univDesc);
    }

    bool _univTrapped;

    /// <summary>Universal code this lowering cannot make yet: the method throws PlatformNotSupportedException at entry (DynTypes.Unsupported,
    /// as shared code's other unsupported operations do), the rest compiles but is never reached.</summary>
    void UniversalTrap(string what)
    {
        _univTrapped = true;
        _univDesc = E.AddLocal(ValType.I32); _univSize = E.AddLocal(ValType.I32);
        E.I32Addr(C.StringLiteral(what));
        E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "Unsupported")));
        E.Op(WOp.Unreachable);
    }

    partial void UniversalType(TypeDesc t, ref bool universal) => universal = Kinds.IsUniversal(t);

    partial void UniversalSize(TypeDesc t, ref bool done) { PushUnivDesc(t); E.Op(WOp.Drop); E.Get(_univSize); done = true; }

    partial void UniversalCounts(TypeDesc t, bool retain, ref bool done)
    {
        // (the address is on the stack: each reference of the value retained or released, as rt.retain_struct / rt.release_struct do; a value
        // with no references (the descriptor's flags) makes no call)
        int a = E.AddLocal(ValType.I32);
        E.Set(a);
        PushUnivDesc(t); E.Load(WOp.I32Load, 8); E.I32(IlCompiler.DescFRef | IlCompiler.DescFHasRefs); E.Op(WOp.I32And);
        E.If();
        E.Get(a); PushUnivDesc(t);
        E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", retain ? "RetainAt" : "ReleaseAt")));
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

    partial void UniversalFrame()
    {
        var owner = UniversalOwner;
        if (owner == null)
        {
            if (_univSlots.Count > 0) UniversalTrap("universal values outside universal code");
            return;
        }
        var arity = Enumerable.Range(0, owner.Instantiation.Length).Count(i => owner.Instantiation[i] == owner.Context.UniversalCanonType);
        if (arity != 1) { UniversalTrap("a universal template of several universal arguments"); return; }
        // (a value whose type holds the argument inside another type (KeyValuePair<T,int>, T?) needs that type's made descriptor: not yet)
        var u = owner.Context.UniversalCanonType;
        if (_body.Blocks.Any(b => b.Phis.Concat(b.Code).Any(n => n.Type is { } nt && nt != u && Kinds.IsUniversal(nt))) || _body.Vars.Any(v => v.Type != u && Kinds.IsUniversal(v.Type)))
        {
            UniversalTrap("a value of a type made over a type argument");
            return;
        }
        int k = Enumerable.Range(0, owner.Instantiation.Length).First(i => owner.Instantiation[i] == owner.Context.UniversalCanonType);
        var def = owner.GetTypeDefinition();
        C.Reflectable(def);
        _univDesc = E.AddLocal(ValType.I32); _univSize = E.AddLocal(ValType.I32);
        bool isStatic = _body.Method.Signature.IsStatic && _body.Method is not ReflectionThunk;
        if (owner.IsValueType)
        {
            // (a universal struct's method: its context is the global's; `this` is the value's address)
            E.GGet(C.CanonCtxGlobal()); E.Tid(C.TypeId(def)); E.I32(k); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", "ArgDescOfId")));
            E.Set(_univDesc);
        }
        else
        {
            // (the exact instance: `this`'s hidden word for an instance method (a reflection thunk's target, its first argument), the context
            // global for a static one; its made layout, which holds the argument's descriptor and the fields' offsets, comes from this thread's
            // last one for the template (two globals: a wasm global is the thread's own) or from DynLayout.CtxLayout)
            var (ge, gl) = C.UnivCtxGlobals(owner);
            _univExact = E.AddLocal(ValType.I32); _univLay = E.AddLocal(ValType.I32);
            if (isStatic) E.GGet(C.CanonCtxGlobal()); else { E.Get(0); E.Load(WOp.I32Load, IlContext.HiddenIdOffset((DefType)owner)); }
            E.Set(_univExact);
            E.Get(_univExact); E.GGet(ge); E.Op(WOp.I32Ne);
            E.If();
            E.Get(_univExact); E.Tid(C.TypeId(def)); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", "CtxLayout"))); E.GSet(gl);
            E.Get(_univExact); E.GSet(ge);
            E.End();
            E.GGet(gl); E.Set(_univLay);
            _univFieldCount = ((MetadataType)def).GetFields().Count(f => !f.IsStatic);
            E.Get(_univLay); E.Load(WOp.I32Load, 16 + 8 * _univFieldCount + 4 + 4 * k); E.Set(_univDesc);
        }
        E.Get(_univDesc); E.Load(WOp.I32Load); E.Set(_univSize);
        if (_univSlots.Count == 0) return;
        // (the frame moves down by the universal storage, n slots of the size rounded to 8: [fb, fb+frame) fixed, then the values)
        int step = E.AddLocal(ValType.I32), total = E.AddLocal(ValType.I32);
        E.Get(_univSize); E.I32(7); E.Op(WOp.I32Add); E.I32(-8); E.Op(WOp.I32And); E.Set(step);
        E.Get(step); E.I32(_univSlots.Count); E.Op(WOp.I32Mul); E.Set(total);
        E.Get(_fb); E.Get(total); E.Op(WOp.I32Sub); E.Tee(_fb); E.GSet(C.StackPointer);
        E.Get(_fb); E.I32(0); E.I32(_frameSize); E.Get(total); E.Op(WOp.I32Add); E.Emit(WOp.MemoryFill);
        for (int i = 0; i < _univSlots.Count; i++)
        {
            E.Get(_fb);
            E.Get(_fb); E.I32(_frameSize); E.Op(WOp.I32Add); if (i > 0) { E.Get(step); E.I32(i); E.Op(WOp.I32Mul); E.Op(WOp.I32Add); }
            E.Store(WOp.I32Store, _univSlots[i]);
        }
    }

    /// <summary>An instance field of a universal template (its offset is the made type's run-time layout's).</summary>
    static bool UniversalField(FieldDesc f) => !f.IsStatic && IlContext.IsUniversalTemplate(f.OwningType);

    /// <summary>A field's index among its definition's instance fields (DynLayout's order).</summary>
    static int UnivFieldIndex(FieldDesc f)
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
            int o = E.AddLocal(ValType.I32);
            E.Set(o);
            E.Get(o); E.Load(WOp.I32Load, IlContext.HiddenIdOffset((DefType)owner)); E.Get(_univExact); E.Op(WOp.I32Eq);
            E.If(ValType.I32);
            E.Get(o); E.Get(_univLay); E.Load(WOp.I32Load, 16 + 4 * UnivFieldIndex(f)); E.Op(WOp.I32Add);
            E.Else();
            E.Get(o); E.Tid(C.TypeId(def)); E.I32(UnivFieldIndex(f));
            E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", "FieldAddress")));
            E.End();
            return;
        }
        E.Tid(C.TypeId(def)); E.I32(UnivFieldIndex(f));
        E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", "FieldAddress")));
    }

    partial void LowerUniversal(Node n, ref bool done)
    {
        if (!IlContext.UniversalActive) return;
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
                int addr = E.AddLocal(ValType.I32);
                Get(n.A[0]);
                if (n.A[0].Kind == VK.Ref && !NonNullAccess(n)) E.Call(C.Rt.NonNull);
                UnivFieldAddr(f);
                E.Set(addr);
                StoreAt(addr, 0, n.A[1], f.FieldType, (n.Moves & 2) != 0, n);
                MovedOut(n);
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
                E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", "BoxValue")));
                Set(n);
                if (moved) Clear(n.A[0]);
                done = true;
                return;
            }
            case Opc.UnboxAny when n.X is TypeDesc ut && Kinds.IsUniversal(ut):
            {
                // (rt.univ_unbox: .NET's exceptions; the copy counts as the plan says a load does)
                Get(n.A[0]); Get(n); PushUnivDesc(ut); E.I32(0);
                E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynLayout", "UnboxValue")));
                if (LoadRetains(n)) { Rc(n, LoadCategory(n)); Get(n); StructCounts(ut, true); }
                done = true;
                return;
            }
            case Opc.TypeOf when n.X is TypeDesc tt && tt == tt.Context.UniversalCanonType && _univDesc >= 0:
                // (typeof(T): the descriptor's exact type; piece A's TypeId slot replaces it)
                PushUnivDesc(tt); E.Load(WOp.I32Load, 12); E.Call(C.FunctionFor(C.CoreMethod("System", "Type", "FromId"))); Set(n); done = true; return;
            case Opc.SizeOf when n.X is TypeDesc st && Kinds.IsUniversal(st):
                PushUnivDesc(st); E.Load(WOp.I32Load); Set(n); done = true; return;
        }
    }
}
