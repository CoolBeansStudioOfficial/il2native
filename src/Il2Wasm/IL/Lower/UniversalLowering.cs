#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;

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
    readonly List<TypeDesc> _univTemplates = [];
    readonly HashSet<TypeDesc> _univTemplateSet = [];
    readonly List<TypeDesc> _univValueTypes = [];
    readonly HashSet<TypeDesc> _univValueSet = [];
    Blob? _univInfo;

    /// <summary>The universal templates made (Lower/OpenGenerics.cs).</summary>
    internal IReadOnlyList<TypeDesc> UniversalTemplates => _univTemplates;

    /// <summary>DynLayout.Info's blob (made when universal code first needs it; filled by FillUnivInfo).</summary>
    internal Blob UnivInfoTable => _univInfo ??= DataBlob(new byte[8], 4);

    /// <summary>A universal template joins the program: its definition's field specs and the descriptors of the value types it may run over.</summary>
    internal void NoteUniversalTemplate(TypeDesc t)
    {
        if (!_univTemplateSet.Add(t)) return;
        _univTemplates.Add(t);
        _ = UnivInfoTable;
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
            case GenericParameterDesc: return;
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
        GenericParameterDesc => true,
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
                w.Add(f.FieldType.IsValueType || f.FieldType.IsGenericParameter ? 0 : 1);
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
}
