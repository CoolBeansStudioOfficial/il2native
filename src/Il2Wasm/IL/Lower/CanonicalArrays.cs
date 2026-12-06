#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Arrays of any element and rank (shift 4 piece C, docs/design/SHIFT-4.md 2.3), the compiler's half; the run time's is Boundary/DynArrays.cs.
// - An array that is not a vector (T[*], T[,], ...) has its exact type id in its header (Lower/MdArrays.cs), so a made one (Array.CreateInstance of
//   an element the program makes no such array of, `new T[n, m]` in shared code) is an object of the program's array of __Canon of its rank (the
//   template: its destroy, copies and casts are the template's) whose exact id rt.exact_tid reads from that word.
// - The templates are made for the ranks the program can ask for (ReflectedArrayRanks): each rank-taking creator its own code calls, takes as a
//   function pointer or reaches by reflection gives its constant rank when the IL gives one, else every rank .NET allows (1 to 32); CoreLib's own
//   calls add nothing by themselves; and the ranks shared code names (`new T[n, m]`) have theirs.
// - A program that makes no instance at run time (no canonical code) has no made arrays: the exact arrays of the element types its reflection
//   names are made instead, of those ranks (as Assemblies.cs RequestArrayTypes makes the vectors).

public sealed partial class IlCompiler
{
    // ---- the hooks of CanonicalSpecs.cs (piece A's file)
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

    /// <summary>The largest rank .NET allows (CoreCLR's MAX_RANK).</summary>
    internal const int MaxArrayRank = 32;

    static readonly bool s_noMdTemplates = Environment.GetEnvironmentVariable("IL2WASM_NO_MD_TEMPLATES") == "1";

    /// <summary>The ranks of the arrays that are not vectors reflection can make (design-lead-4's rule, coord shift-4-arrays 2026-12-06 020500):
    /// a rank-taking creator (Array.CreateInstance with lengths, Type.MakeArrayType(int)) called from code outside CoreLib, or reachable by
    /// reflection (a MethodInfo.Invoke thunk of it) or as a function pointer (a ldftn outside CoreLib): the call's constant rank when the IL gives it, else every rank.
    /// CoreLib's own calls add nothing by themselves: their ranks come from what the program passes in (a SignatureArrayType the program made
    /// with MakeArrayType, counted at that call). `any` when some site's rank is not known.</summary>
    (SortedSet<int> Ranks, bool Any) ReflectedArrayRanks()
    {
        var ranks = new SortedSet<int>();
        bool any = false;
        foreach (var m in ArrayCreators())
            if (RankTaking(m) && _methodThunks.ContainsKey(m)) { any = true; if (s_traceCreatorSites) Console.Error.WriteLine($"array creator site: reflection thunk of {m}"); }
        foreach (var m in _functions.Keys.Concat(_why.Keys).ToList())
        {
            if (m.GetTypicalMethodDefinition() is not EcmaMethod em || (em.Module == _ctx.SystemModule && !s_traceCreatorSites)) continue;
            var sites = CreatorSites(em);
            if (em.Module == _ctx.SystemModule) continue; // (traced only: CoreLib's ranks come from what the program passes in)
            foreach (int r in sites)
            {
                if (r < 0) any = true; else ranks.Add(r);
            }
        }
        if (s_traceCreatorSites) Console.Error.WriteLine($"array creator ranks: any={any} {string.Join(",", ranks)}");
        return (ranks, any);
    }

    static readonly bool s_traceCreatorSites = Environment.GetEnvironmentVariable("IL2WASM_TRACE_ARRAY_CREATORS") == "1";
    readonly Dictionary<EcmaMethod, int[]> _creatorSites = new();

    /// <summary>A creator whose rank is an argument: Array.CreateInstance with lengths as arrays or as two or three ints, Type.MakeArrayType(int)
    /// (any override); CreateInstance(Type, int) makes a vector and CreateInstanceFromArrayType's rank is its array type's (made by one of these).</summary>
    static bool RankTaking(MethodDesc m)
    {
        string name = m.GetName();
        if (name is not ("MakeArrayType" or "CreateInstance") || m.HasInstantiation) return false;
        var sig = m.Signature;
        if (name == "MakeArrayType") return sig.Length == 1;
        if ( m.OwningType is not MetadataType mt || mt.GetName() != "Array" || mt.GetNamespace() != "System") return false;
        return sig.Length >= 2 && (sig[1] is ArrayType || sig.Length >= 3 && sig[1].IsWellKnownType(WellKnownType.Int32));
    }

    /// <summary>The ranks of the rank-taking creator calls in a method's IL (-1: one whose rank the IL does not give): a fixed overload's own rank,
    /// MakeArrayType(n) after a constant n, lengths `new int[] { ... }` of a constant size made just before the call; also a ldftn of one.</summary>
    int[] CreatorSites(EcmaMethod em)
    {
        if (_creatorSites.TryGetValue(em, out var found)) return found;
        var list = new List<int>();
        if (Internal.IL.EcmaMethodIL.Create(em) is { } il)
        {
            var bytes = il.GetILBytes();
            // (the branch targets: a value seen just before one may not be the only one reaching it (`c ? 2 : 3`), so what was seen ends there)
            var targets = new HashSet<int>();
            var rd = new Internal.IL.ILReader(bytes);
            while (rd.HasNext)
            {
                var op = rd.ReadILOpcode();
                if (op is >= Internal.IL.ILOpcode.br_s and <= Internal.IL.ILOpcode.blt_un or Internal.IL.ILOpcode.leave or Internal.IL.ILOpcode.leave_s)
                    targets.Add(rd.ReadBranchDestination(op));
                else if (op == Internal.IL.ILOpcode.switch_)
                {
                    uint n = rd.ReadILUInt32();
                    int end = rd.Offset + checked((int)(n * 4));
                    for (uint i = 0; i < n; i++) targets.Add(end + (int)rd.ReadILUInt32());
                }
                else rd.Skip(op);
            }
            rd = new Internal.IL.ILReader(bytes);
            int lastConst = int.MinValue, lastLenArray = -1;
            while (rd.HasNext)
            {
                if (targets.Contains(rd.Offset)) { lastConst = int.MinValue; lastLenArray = -1; }
                var op = rd.ReadILOpcode();
                int c = op switch
                {
                    >= Internal.IL.ILOpcode.ldc_i4_0 and <= Internal.IL.ILOpcode.ldc_i4_8 => op - Internal.IL.ILOpcode.ldc_i4_0,
                    Internal.IL.ILOpcode.ldc_i4_m1 => -1,
                    Internal.IL.ILOpcode.ldc_i4_s => (sbyte)rd.ReadILByte(),
                    Internal.IL.ILOpcode.ldc_i4 => (int)rd.ReadILUInt32(),
                    _ => 0,
                };
                // (int.MinValue itself, "no constant" here, is no rank either)
                if (op is >= Internal.IL.ILOpcode.ldc_i4_m1 and <= Internal.IL.ILOpcode.ldc_i4) { lastConst = c; continue; }
                if (op == Internal.IL.ILOpcode.newarr)
                {
                    // (lengths as `new int[] { a, b, c }`: its size, when constant)
                    var at = il.GetObject(rd.ReadILToken(), NotFoundBehavior.ReturnNull) as TypeDesc;
                    lastLenArray = at != null && at.IsWellKnownType(WellKnownType.Int32) && lastConst is >= 0 ? lastConst : -1;
                    lastConst = int.MinValue;
                    continue;
                }
                if (op is Internal.IL.ILOpcode.call or Internal.IL.ILOpcode.callvirt or Internal.IL.ILOpcode.ldftn or Internal.IL.ILOpcode.ldvirtftn or Internal.IL.ILOpcode.newobj)
                {
                    var callee = il.GetObject(rd.ReadILToken(), NotFoundBehavior.ReturnNull) as MethodDesc;
                    // (a call that may hand back another array ends the lengths array seen; RuntimeHelpers.InitializeArray fills it)
                    if (callee?.GetName() != "InitializeArray" && !(callee != null && RankTaking(callee) && callee.GetName() == "CreateInstance" && callee.Signature[1] is ArrayType)) lastLenArray = -1;
                    if (callee is { } target && RankTaking(target))
                    {
                        var sig = target.Signature;
                        int r = op is Internal.IL.ILOpcode.ldftn or Internal.IL.ILOpcode.ldvirtftn ? -1
                            : target.GetName() == "MakeArrayType" ? (lastConst == int.MinValue ? -1 : lastConst is >= 1 and <= MaxArrayRank ? lastConst : 0)
                            : sig[1] is ArrayType ? (lastLenArray < 0 ? -1 : lastLenArray is >= 1 and <= MaxArrayRank ? lastLenArray : 0)
                            : sig.Length - 1;
                        // (0: a constant rank .NET refuses (0, negative, above 32: its exceptions), which makes nothing)
                        if (r != 0) list.Add(r);
                        if (s_traceCreatorSites) Console.Error.WriteLine($"array creator site: {em} -> {target}: rank {(r < 0 ? "any" : r == 0 ? "none (.NET throws)" : r.ToString())}");
                    }
                    lastConst = int.MinValue;
                    continue;
                }
                // (an element of the lengths array (dup, ldc, stelem) keeps the size seen; anything else that is not a constant ends it)
                if (op is not (Internal.IL.ILOpcode.dup or Internal.IL.ILOpcode.stelem_i4 or Internal.IL.ILOpcode.ldtoken or Internal.IL.ILOpcode.ldloc_0 or Internal.IL.ILOpcode.ldloc_1
                    or Internal.IL.ILOpcode.ldloc_2 or Internal.IL.ILOpcode.ldloc_3 or Internal.IL.ILOpcode.ldloc_s or Internal.IL.ILOpcode.ldarg_0
                    or Internal.IL.ILOpcode.ldarg_1 or Internal.IL.ILOpcode.ldarg_2 or Internal.IL.ILOpcode.ldarg_3 or Internal.IL.ILOpcode.ldarg_s))
                    lastLenArray = -1;
                lastConst = int.MinValue;
                rd.Skip(op);
            }
        }
        return _creatorSites[em] = list.ToArray();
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
        if (s_traceCreatorSites) Console.Error.WriteLine("RequestArrayTemplates");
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
