#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>Multi-dimensional arrays (T[,], T[*]): the layout the runtime's Array reads (Array.Mono.cs GetLengthOf,
/// GetLowerBound, Il2NativeArrays.Data): the header, the total length at 12, each dimension's length at 16 + 4 d, each
/// dimension's lower bound at 16 + 4 rank + 4 d, the array's exact type id at 16 + 8 rank (a made array's own id, which
/// its header, the template's, does not say: Boundary/DynArrays.cs), the elements from (20 + 8 rank) rounded up to 8. A
/// one-dimensional vector (T[]) has the length at 12 and its elements from 16. Lower bounds are .NET's: an index is
/// taken relative to its dimension's bound. The array's Get, Set and Address methods and its constructors are
/// generated here (they have no IL: ECMA-335 II.14.2).</summary>
public sealed partial class IlCompiler
{
    /// <summary>The offset of element 0 in an array of the type.</summary>
    internal static int ArrayDataOffset(ArrayType a) => a.IsSzArray ? 16 : MdDataOffset(a.Rank);

    /// <summary>The offset of element 0 in a multi-dimensional array of the rank (lengths, lower bounds, the exact id before it).</summary>
    internal static int MdDataOffset(int rank) => (20 + 8 * rank + 7) / 8 * 8;

    /// <summary>The offsets in a multi-dimensional array of a dimension's length, its lower bound, and the exact id.</summary>
    internal static int MdLengthAt(int d) => 16 + 4 * d;
    internal static int MdLowerBoundAt(int rank, int d) => 16 + 4 * rank + 4 * d;
    internal static int MdExactIdAt(int rank) => 16 + 8 * rank;

    /// <summary>The layout code rt.array_rank answers (Il2NativeArrays.RankOf, Rt.ArrayRankAt): 1 for a vector, 2 rank + 1 for any other
    /// array, so `code == 1` is a vector's test and (16 + 4 code) rounded up to 8 is the offset of element 0 in both.</summary>
    internal static int ArrayLayoutCode(ArrayType a) => a.IsSzArray ? 1 : 2 * a.Rank + 1;

    readonly Dictionary<(ArrayType, int, bool), LowFunction> _mdCtors = new();
    readonly Dictionary<MethodDesc, LowFunction> _mdMethods = new();

    /// <summary>newobj T[,]::.ctor(lengths) (n = rank) or .ctor(lower bound, length, ...) (n = 2 rank): the array. `shared`: the canonical
    /// form's constructor in shared code (CanonicalArrays.cs), with the exact array type's id as one more argument: the header is that type's own
    /// when the program makes it, else its template's (DynTypes.HeaderId), and the exact id word is the exact type's. An object whose header is
    /// a template of made arrays (an array of __Canon) has one more word after its elements, as the destroy of such a template frees.</summary>
    internal LowFunction MdArrayCtor(ArrayType at, int nArgs, bool shared = false)
    {
        if (_mdCtors.TryGetValue((at, nArgs, shared), out var f)) return f;
        Constructed(at);
        if (InJob)
        {
            var sig = new VK[nArgs + (shared ? 1 : 0)];
            Array.Fill(sig, VK.I32);
            return JobFn(_mdCtors, "md ctor", (at, nArgs, shared), (shared ? "rt.md_new_shared " : "rt.md_new ") + at + (nArgs == 2 * at.Rank ? " bounds" : ""), new LowSig(sig, [VK.I32]), () => MdArrayCtor(at, nArgs, shared)); // (at the join)
        }
        int rank = at.Rank;
        bool bounds = nArgs == 2 * rank;
        if (!bounds && nArgs != rank) throw new NotSupportedException($"a constructor of {at} with {nArgs} arguments");
        var ps = new VK[nArgs + (shared ? 1 : 0)];
        Array.Fill(ps, VK.I32);
        f = Module.AddFunction((shared ? "rt.md_new_shared " : "rt.md_new ") + at + (bounds ? " bounds" : ""), new LowSig(ps, [VK.I32]));
        _mdCtors[(at, nArgs, shared)] = f;
        var e = new LowBuilder(f);
        int es = SizeOfAny(at.ElementType);
        int total = e.AddLocal(VK.I64), arr = e.AddLocal(VK.I32);
        int exactArg = nArgs, header = shared ? e.AddLocal(VK.I32) : -1;
        bool templateElements = (at.ElementType is CanonBaseType || IlContext.IsCanonStruct(at.ElementType));
        int Len(int d) => bounds ? 2 * d + 1 : d;
        // (each length checked as .NET's newobj does: a negative one is an OverflowException; a bound plus its length
        // past int.MaxValue too)
        e.I64(1); e.Set(total);
        for (int d = 0; d < rank; d++)
        {
            e.Get(Len(d)); e.I32(0); e.Op(LOp.I32LtS); e.If(); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "Overflow"))); e.End();
            if (bounds)
            {
                e.Get(2 * d); e.Op(LOp.I64ExtendI32S); e.Get(Len(d)); e.Op(LOp.I64ExtendI32U); e.Op(LOp.I64Add); e.I64(0x80000000L); e.Op(LOp.I64GtS);
                e.If(); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "Overflow"))); e.End();
            }
            e.Get(total); e.Get(Len(d)); e.Op(LOp.I64ExtendI32U); e.Op(LOp.I64Mul); e.Set(total);
            // (past the largest array: out of memory, before the product can wrap)
            e.Get(total); e.I64(0x7FFFFFFFL); e.Op(LOp.I64GtU); e.If(); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "OutOfMemory"))); e.End();
        }
        e.Get(total); e.Op(LOp.I32WrapI64); e.I32(es);
        if (shared)
        {
            e.Get(exactArg); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "HeaderId"))); e.Set(header); e.Get(header);
            // (the size: one more word when the header is a template's, not the exact type's own)
            e.I32(ArrayDataOffset(at) + 4); e.I32(ArrayDataOffset(at)); e.Get(header); e.Get(exactArg); e.Op(LOp.I32Ne); e.Select();
        }
        else { e.Tid(TypeId(at)); e.I32(ArrayDataOffset(at) + (templateElements ? 4 : 0)); }
        e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "AllocArrayWithHeader")));
        e.Set(arr);
        if (!at.IsSzArray)
        {
            for (int d = 0; d < rank; d++)
            {
                e.Get(arr); e.Get(Len(d)); e.Store(LOp.I32Store, MdLengthAt(d));
                if (bounds) { e.Get(arr); e.Get(2 * d); e.Store(LOp.I32Store, MdLowerBoundAt(rank, d)); }
            }
            e.Get(arr); if (shared) e.Get(exactArg); else e.Tid(TypeId(at)); e.Store(LOp.I32Store, MdExactIdAt(rank));
        }
        e.Get(arr);
        return f;
    }

    /// <summary>An array type's Get, Set or Address (this, indices[, value]): bounds-checked, row-major.</summary>
    LowFunction MdArrayMethod(ArrayMethod am)
    {
        if (_mdMethods.TryGetValue(am, out var f)) return f;
        var at = (ArrayType)am.OwningType;
        if (am.Kind is not (ArrayMethodKind.Get or ArrayMethodKind.Set or ArrayMethodKind.Address))
            throw new NotSupportedException($"the array method {am} ({am.Kind})");
        f = Module.AddFunction("rt.md " + am.Kind + " " + at, Sig(am));
        _mdMethods[am] = f;
        _functions[am] = f;
        var e = new LowBuilder(f);
        int rank = at.Rank;
        var et = at.ElementType;
        int es = SizeOfAny(et);
        int lin = e.AddLocal(VK.I32), addr = e.AddLocal(VK.I32);
        e.Get(0); e.Call(Rt.NonNull); e.Drop();
        e.I32(0); e.Set(lin);
        int ix = e.AddLocal(VK.I32);
        for (int d = 0; d < rank; d++)
        {
            // (one dimension's index relative to its lower bound, unsigned against its length: below the bound is out of range too)
            int len = at.IsSzArray ? 12 : MdLengthAt(d);
            e.Get(1 + d); if (!at.IsSzArray) { e.Get(0); e.Load(LOp.I32Load, MdLowerBoundAt(rank, d)); e.Op(LOp.I32Sub); } e.Set(ix);
            e.Get(ix); e.Get(0); e.Load(LOp.I32Load, len); e.Op(LOp.I32GeU);
            e.If(); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "IndexOutOfRange"))); e.End();
            if (d > 0) { e.Get(lin); e.Get(0); e.Load(LOp.I32Load, len); e.Op(LOp.I32Mul); e.Get(ix); e.Op(LOp.I32Add); e.Set(lin); }
            else { e.Get(ix); e.Set(lin); }
        }
        e.Get(0); e.I32(ArrayDataOffset(at)); e.Op(LOp.I32Add); e.Get(lin); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Set(addr);
        var k = Kinds.Of(et);
        switch (am.Kind)
        {
            case ArrayMethodKind.Address:
                // (a reference element's address is not given out of an array of another type: string[,] seen as object[,],
                // ArrayTypeMismatchException, as an address of a covariant element is not a store that can be checked)
                if (k == VK.Ref)
                {
                    e.Get(0); e.Load(LOp.I32Load, 4); e.Tid(TypeId(at)); e.Op(LOp.I32Ne);
                    e.If(); e.Call(FunctionFor(CoreMethod("System", "ThrowHelper", "ThrowArrayTypeMismatchException"))); e.End();
                }
                e.Get(addr);
                break;
            case ArrayMethodKind.Get:
                if (k == VK.Struct)
                {
                    // (into the caller's buffer, the last parameter, with counts of its own)
                    int buf = f.Sig.Params.Length - 1;
                    e.Get(buf); e.Get(addr); e.I32(es); e.Emit(LOp.MemoryCopy);
                    if (Kinds.Counted(et)) { e.Get(buf); e.Call(Rt.RetainStruct(et)); }
                }
                else
                {
                    e.Get(addr); LoadOf(e, et);
                    if (k == VK.Ref) e.Call(Rt.Retain);
                }
                break;
            case ArrayMethodKind.Set:
            {
                int v = 1 + rank;
                if (k == VK.Struct && _groups is { } gs && gs.IsInsideElements(at) && LinksLeaves(et))
                {
                    // (references that can close a cycle: each a store through its address, linked at its slot, as a
                    // vector's struct element's copy is)
                    e.Get(addr); e.Get(v); e.Call(CopyAssignFn(et));
                }
                else if (k == VK.Struct)
                {
                    // (the value is the caller's copy: copied in with counts of the array's own; the old released)
                    if (Kinds.Counted(et)) { e.Get(addr); e.Call(Rt.ReleaseStruct(et)); }
                    e.Get(addr); e.Get(v); e.I32(es); e.Emit(LOp.MemoryCopy);
                    if (Kinds.Counted(et)) { e.Get(addr); e.Call(Rt.RetainStruct(et)); }
                }
                else if (k == VK.Ref)
                {
                    // (a reference into an array of another type, string[,] seen as object[,]: the covariance check first)
                    e.Get(0); e.Load(LOp.I32Load, 4); e.Tid(TypeId(at)); e.Op(LOp.I32Ne);
                    e.If(); e.Get(0); e.Get(v); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "StoreCheck"))); e.End();
                    int old = e.AddLocal(VK.I32);
                    if (_groups is { } g && g.IsInsideElements(at))
                    {
                        // (elements that can close a cycle: the store is a Link, as a vector's element store is, slot 0 for
                        // an element (FunctionLowering.StoreLinked); threads: inside the store's region)
                        int took = -1;
                        if (ThreadBuild) { took = e.AddLocal(VK.I32); e.Get(0); e.Get(addr); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "StoreLockIf"))); e.Set(took); }
                        e.Get(v); e.Call(Rt.Retain); e.Get(0); e.I32(0); e.Call(ArenaLinkFn); e.Set(v);
                        if (ThreadBuild)
                        {
                            e.Get(took); e.I32(1); e.Op(LOp.I32Eq);
                            e.If(VK.I32);
                            e.Get(addr); e.Get(v); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "RegionExchange")));
                            e.Else();
                            e.Get(addr); e.Get(v); e.Call(StoreRefFn);
                            e.End();
                            e.Set(old);
                        }
                        else { e.Get(addr); e.Load(LOp.I32Load); e.Set(old); e.Get(addr); e.Get(v); e.Store(LOp.I32Store); }
                        e.Get(old); e.Get(0); e.I32(0); e.Call(ArenaUnlinkFn);
                        if (ThreadBuild) { e.Get(took); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", "StoreUnlockIf"))); }
                        break;
                    }
                    e.Get(addr); e.Load(LOp.I32Load); e.Set(old);
                    e.Get(addr); e.Get(v); e.Call(Rt.Retain); e.Store(LOp.I32Store);
                    e.Get(old); e.Call(Rt.Release);
                }
                else { e.Get(addr); e.Get(v); StoreOf(e, et); }
                break;
            }
        }
        return f;
    }

    internal static void LoadOf(LowBuilder e, TypeDesc t, int offset = 0)
    {
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: e.Load(LOp.I32Load8U, offset); break;
            case TypeFlags.SByte: e.Load(LOp.I32Load8S, offset); break;
            case TypeFlags.Char: case TypeFlags.UInt16: e.Load(LOp.I32Load16U, offset); break;
            case TypeFlags.Int16: e.Load(LOp.I32Load16S, offset); break;
            case TypeFlags.Int64: case TypeFlags.UInt64: e.Load(LOp.I64Load, offset); break;
            case TypeFlags.Single: e.Load(LOp.F32Load, offset); break;
            case TypeFlags.Double: e.Load(LOp.F64Load, offset); break;
            case TypeFlags.Enum: LoadOf(e, t.UnderlyingType, offset); break;
            default: e.Load(LOp.I32Load, offset); break;
        }
    }

    internal static void StoreOf(LowBuilder e, TypeDesc t, int offset = 0)
    {
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: case TypeFlags.SByte: e.Store(LOp.I32Store8, offset); break;
            case TypeFlags.Char: case TypeFlags.UInt16: case TypeFlags.Int16: e.Store(LOp.I32Store16, offset); break;
            case TypeFlags.Int64: case TypeFlags.UInt64: e.Store(LOp.I64Store, offset); break;
            case TypeFlags.Single: e.Store(LOp.F32Store, offset); break;
            case TypeFlags.Double: e.Store(LOp.F64Store, offset); break;
            case TypeFlags.Enum: StoreOf(e, t.UnderlyingType, offset); break;
            default: e.Store(LOp.I32Store, offset); break;
        }
    }
}
