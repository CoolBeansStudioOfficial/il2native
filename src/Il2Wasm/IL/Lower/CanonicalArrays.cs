#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Arrays of any element and rank (shift 4 piece C, docs/design/SHIFT-4.md 2.3), the compiler's half; the run time's is Boundary/DynArrays.cs.
// - An array that is not a vector (T[*], T[,], ...) has its exact type id in its header (Lower/MdArrays.cs), so a made one (Array.CreateInstance of
//   an element the program makes no such array of, `new T[n, m]` in shared code) is an object of the program's array of __Canon of its rank (the
//   template: its destroy, copies and casts are the template's) whose exact id rt.exact_tid reads from that word.
// - The templates are made for the ranks the program can ask for: the ranks of the fixed CreateInstance overloads it calls (2, 3), every rank .NET
//   allows when it calls an overload whose rank is an array's length or MakeArrayType(int), and the ranks shared code names (`new T[n, m]`).
// - A program that makes no instance at run time (no canonical code) has no made arrays: the exact arrays of the element types its reflection
//   names are made instead, of those ranks (as Assemblies.cs RequestArrayTypes makes the vectors).

public sealed partial class IlCompiler
{
    // ---- the hooks of CanonicalSpecs.cs (piece A's file, work/shift-4-dict e4bbea7): until they are merged here these are compiled only with
    // CANON_ARRAY_HOOKS (a partial method's body needs its declaration); without them CanonicalSpecs.cs keeps today's SZ cases.
#if CANON_ARRAY_HOOKS
    /// <summary>Whether the program makes arrays of an element the flow does not follow (Array.CreateInstance(Type.GetType(name), ...), MakeArrayType of
    /// such a Type): the made-type machinery (made arrays over the templates __Canon[], __Canon[,], ...) is on for it, as for canonical code
    /// (CanonicalSpecs.cs MadeArraysWantedHook: CanonActive, RequestDynTypes). design-lead-4's ruling, coord shift-4-arrays 2026-12-05.</summary>
    partial void MadeArraysWantedHook(ref bool wanted) => wanted = IlContext.CanonEnabled && !s_noMdTemplates && Facts.ArrayElementUnknown;

    /// <summary>rt.exact_tid's cases for made arrays (CanonicalSpecs.cs EmitExactTid's hook): a made vector's exact id is the word after its elements
    /// (the vector templates: __Canon[], the arrays of shared structs); any other array's is in its header, so only the templates of made
    /// arrays that are not vectors (__Canon[,], ...) need a case: every other array's word is its own id, which the header says too.</summary>
    partial void EmitMadeArrayExactTidHook(Emitter e, int tid, Func<TypeDesc, int> final, ref bool emitted)
    {
        emitted = true;
        foreach (var (cat, es) in CanonArrayTemplates())
        {
            e.Get(tid); e.I32(final(cat)); e.Op(WOp.I32Eq); e.If();
            if (cat.IsSzArray) { e.Get(0); e.Get(0); e.Load(WOp.I32Load, 12); e.I32(es); e.Op(WOp.I32Mul); e.Op(WOp.I32Add); e.Load(WOp.I32Load, 16); }
            else { e.Get(0); e.Load(WOp.I32Load, MdExactIdAt(cat.Rank)); }
            e.Op(WOp.Return);
            e.End();
        }
    }

    /// <summary>The program's arrays of __Canon that are not vectors (the templates of the made arrays of their ranks).</summary>
    partial void MdTemplatesHook(List<ArrayType> into) => into.AddRange(_constructedOrder.OfType<ArrayType>().Where(a => !a.IsSzArray && a.ElementType is CanonBaseType && _typeIds.ContainsKey(a)));
#endif

    /// <summary>The largest rank .NET allows (CoreCLR's MAX_RANK).</summary>
    internal const int MaxArrayRank = 32;

    static readonly bool s_noMdTemplates = Environment.GetEnvironmentVariable("IL2WASM_NO_MD_TEMPLATES") == "1";

    /// <summary>The ranks of the arrays that are not vectors reflection can make, from the CreateInstance overloads and MakeArrayType(int) the
    /// program calls; `any` when one of them takes the rank from its arguments.</summary>
    (SortedSet<int> Ranks, bool Any) ReflectedArrayRanks()
    {
        var ranks = new SortedSet<int>();
        bool any = false;
        foreach (var m in ArrayCreators())
        {
            if (!_functions.ContainsKey(m) && !_why.ContainsKey(m)) continue; // (compiled: plain or as a variant)
            var sig = m.Signature;
            if (m.GetName() == "MakeArrayType") { if (sig.Length == 1) any = true; continue; }
            // (CreateInstance(Type, int, int) and (Type, int, int, int): their rank; the others take lengths as arrays (any rank, and rank 1
            // with lower bounds: T[*]))
            if (m.GetName() == "CreateInstance" && sig.Length is 3 or 4 && Enumerable.Range(1, sig.Length - 1).All(i => sig[i].IsWellKnownType(WellKnownType.Int32))) ranks.Add(sig.Length - 1);
            else if (sig.Length >= 2 && sig[1] is ArrayType) any = true;
        }
        return (ranks, any);
    }

    List<MethodDesc>? _arrayCreators;

    /// <summary>Array.CreateInstance, Array.CreateInstanceFromArrayType and RuntimeType.MakeArrayType, every overload.</summary>
    IEnumerable<MethodDesc> ArrayCreators()
    {
        if (_arrayCreators != null) return _arrayCreators;
        _arrayCreators = [];
        if (_ctx.SystemModule.GetType("System"u8, "Array"u8, throwIfNotFound: false) is MetadataType arr)
            _arrayCreators.AddRange(arr.GetMethods().Where(m => m.GetName() is "CreateInstance" or "CreateInstanceFromArrayType"));
        if (_ctx.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false) is MetadataType rt)
            _arrayCreators.AddRange(rt.GetMethods().Where(m => m.GetName() == "MakeArrayType"));
        return _arrayCreators;
    }

    /// <summary>A round step (Assemblies.cs RequestArrayTypes): the arrays that are not vectors reflection can make. With canonical code, the
    /// program's arrays of __Canon of each such rank (the templates of made arrays); without, the exact arrays of the element types the program's
    /// reflection names. True: something was constructed.</summary>
    bool RequestArrayTemplates(IEnumerable<TypeDesc> elements)
    {
        if (s_noMdTemplates) return false;
        var (ranks, any) = ReflectedArrayRanks();
        bool made = false;
        void Make(TypeDesc at)
        {
            if (_constructed.Contains(at)) return;
            Constructed(at); Reflectable(at);
            made = true;
        }
        if (ranks.Count == 0 && !any) return false;
        bool canon = CanonActive;
        // (a made array of a reference element: every rank the program can ask for)
        if (canon)
            foreach (int r in any ? Enumerable.Range(1, MaxArrayRank) : ranks) Make(_ctx.CanonType.MakeArrayType(r));
        // (the exact arrays of the elements the program names, those of value types always (no template holds them); an overload whose rank is
        // not fixed: the ranks .NET's own programs use, 1 (T[*], lower bounds) to 3)
        var exact = new SortedSet<int>(ranks);
        if (any) { exact.Add(1); exact.Add(2); exact.Add(3); }
        foreach (var t in elements.ToList())
        {
            if (canon && !t.IsValueType) continue;
            foreach (int r in exact) Make(t.MakeArrayType(r));
        }
        return made;
    }

    /// <summary>newobj of an array that is not a vector in shared code (`new T[n, m]`, the canonical form __Canon[,]): the constructor's arguments, then
    /// the exact array type's id (the lookup's); MdArrays.cs MdArrayCtor's shared form.</summary>
    internal WasmFunction MdArrayCtorShared(ArrayType at, int nArgs)
    {
        Reflectable(at);
        return MdArrayCtor(at, nArgs, shared: true);
    }
}

// (FunctionLowering.NewObj's MdNew hook is shift 1's, on work/shift-1-parallel b817e3b: until it is merged here the body is compiled only with
// MD_NEW_HOOK, and `new T[n, m]` in shared code keeps the exact constructor of __Canon[,])
#if MD_NEW_HOOK
sealed partial class FunctionLowering
{
    /// <summary>FunctionLowering.NewObj's md-array hook: in shared code (the array type depends on a type argument: a lookup gives its exact id) the
    /// canonical constructor that stores the exact id; exact code keeps MdArrayCtor.</summary>
    partial void MdNew(Node n, ArrayType mat, int argCount, ref bool done)
    {
        if (RdTypeOf(n) is not { } rdType) return;
        E.Get(RdTid(n, rdType));
        E.Call(C.MdArrayCtorShared(mat, argCount));
        done = true;
    }
}
#endif
