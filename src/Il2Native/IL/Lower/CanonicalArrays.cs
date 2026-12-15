#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

/// <summary>An array's offset of element 0 as a dispatcher's case has it: a constant, or a local (CanonicalArrays.cs DataAtCase).</summary>
readonly record struct DataAt(int Const, int Local = -1)
{
    public void Push(LowBuilder e) { if (Local >= 0) e.Get(Local); else e.I32(Const); }
}

// Arrays of any element and rank, the compiler's half; the run time's is Boundary/DynArrays.cs.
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
    // ---- the hooks of CanonicalSpecs.cs (file)
    /// <summary>Whether the program makes arrays of an element the flow does not follow (Array.CreateInstance(Type.GetType(name), ...), MakeArrayType of
    /// such a Type): the made-type machinery (made arrays over the templates __Canon[], __Canon[,], ...) is on for it, as for canonical code
    /// (CanonicalSpecs.cs MadeArraysWantedHook: CanonActive, RequestDynTypes).</summary>
    partial void MadeArraysWantedHook(ref bool wanted) => wanted = Facts.ArrayElementUnknown;

    /// <summary>rt.exact_tid's cases for made arrays (CanonicalSpecs.cs EmitExactTid's hook): a made vector's exact id is the word after its elements
    /// (the vector templates: __Canon[], the arrays of shared structs); any other array's is in its header, so only the templates of made
    /// arrays that are not vectors (__Canon[,], ...) need a case: every other array's word is its own id, which the header says too.</summary>
    partial void EmitMadeArrayExactTidHook(LowBuilder e, int tid, Func<TypeDesc, int> final, ref bool emitted)
    {
        emitted = true;
        var cases = new List<(TypeDesc, int, Action)>();
        foreach (var (cat, es) in CanonArrayTemplates())
            cases.Add((cat, final(cat), () =>
            {
                if (IsUnivArray(cat)) { EmitUnivArrayExactTid(e); return; }
                if (cat.IsSzArray) { e.Get(0); e.Get(0); e.Load(LOp.I32Load, 12); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Load(LOp.I32Load, 16); }
                // (a rank-generic template: the exact id at 16 + 8 rank)
                else if (RankGeneric(cat)) { e.Get(0); e.Get(tid); EmitTemplateRankOfId(e); e.I32(3); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Load(LOp.I32Load, 16); }
                else { e.Get(0); e.Load(LOp.I32Load, MdExactIdAt(cat.Rank)); }
                e.Return();
            }));
        EmitIdCases(e, tid, cases);
    }

    /// <summary>The program's arrays of __Canon that are not vectors (the templates of the made arrays of their ranks).</summary>
    partial void MdTemplatesHook(List<ArrayType> into)
    {
        foreach (var t in _constructedOrder)
            if (t is ArrayType { IsSzArray: false, ElementType: CanonBaseType } a && _typeIds.ContainsKey(a)) into.Add(a);
    }

    // ---- rank-generic templates
    // The templates of made md arrays (__Canon[*], __Canon[,], ...) differ only in what the rank gives: the offset of element 0, the layout
    // code, the offset of the exact id. With two or more, each run-time dispatcher's cases for them are one case: its body reads the rank of
    // the array from a byte table by its header's id (the template's) and computes those at run time. Per rank only data is left: the
    // type's record, its cast rows, a byte of the table.

    HashSet<TypeDesc>? _rankGeneric;
    Blob? _mdRankTable;
    int _mdRankMin;

    /// <summary>Whether x is a template of made md arrays whose cases are rank-generic (late: the final ids are known).</summary>
    internal bool RankGeneric(TypeDesc x)
    {
        if (x is not ArrayType { IsSzArray: false, ElementType: CanonBaseType }) return false;
        if (_rankGeneric == null)
        {
            var l = new List<ArrayType>();
            MdTemplatesHook(l);
            _rankGeneric = l.Count < 2 ? [] : [.. l];
        }
        return _rankGeneric.Contains(x);
    }

    /// <summary>The rank of the template whose id is on the stack (one of RankGeneric's): its byte in the table, by id.</summary>
    void EmitTemplateRankOfId(LowBuilder e)
    {
        if (_mdRankTable == null)
        {
            var ids = new List<(int id, int rank)>();
            int max = int.MinValue;
            _mdRankMin = int.MaxValue;
            foreach (var t in _rankGeneric!)
            {
                int id = _finalIds[_typeIds[t]];
                ids.Add((id, ((ArrayType)t).Rank));
                if (id < _mdRankMin) _mdRankMin = id;
                if (id > max) max = id;
            }
            var bytes = new byte[max - _mdRankMin + 1];
            foreach (var (id, rank) in ids) bytes[id - _mdRankMin] = (byte)rank;
            _mdRankTable = DataBlob(bytes, 1);
        }
        e.I32(_mdRankMin); e.Op(LOp.I32Sub); e.I32Addr(_mdRankTable); e.Op(LOp.I32Add); e.Load(LOp.I32Load8U);
    }

    /// <summary>The rank of the array in local obj, of a rank-generic template (its header's id).</summary>
    void EmitTemplateRank(LowBuilder e, int obj) { e.Get(obj); e.Load(LOp.I32Load, 4); EmitTemplateRankOfId(e); }

    /// <summary>From a rank on the stack: the offset of element 0 (MdDataOffset), (20 + 8 rank + 7) rounded down to 8.</summary>
    static void EmitMdDataOffsetOfRank(LowBuilder e) { e.I32(3); e.Op(LOp.I32Shl); e.I32(27); e.Op(LOp.I32Add); e.I32(-8); e.Op(LOp.I32And); }

    /// <summary>The offset of element 0 in the array in local obj, an array of type at: a constant, or for a rank-generic template computed
    /// from its rank.</summary>
    internal void EmitDataOffset(LowBuilder e, ArrayType at, int obj = 0)
    {
        if (RankGeneric(at)) { EmitTemplateRank(e, obj); EmitMdDataOffsetOfRank(e); }
        else e.I32(ArrayDataOffset(at));
    }

    /// <summary>A dispatcher's data offset for a case of array type a, with the case's id in local tid: the constant, or (a rank-generic
    /// template) a local set here from the id's rank, so both arrays of a copy (same rank) take it.</summary>
    internal DataAt DataAtCase(LowBuilder e, ArrayType a, int tid)
    {
        if (!RankGeneric(a)) return new DataAt(ArrayDataOffset(a));
        int l = e.AddLocal(VK.I32);
        e.Get(tid); EmitTemplateRankOfId(e); EmitMdDataOffsetOfRank(e); e.Set(l);
        return new DataAt(0, l);
    }

    /// <summary>An if-chain dispatcher's cases by final type id (`tid == id: body`). The rank-generic templates' cases are one case per class
    /// of identical bodies (SameCases), their ids tested together, at the place of the first; every other case as it was.</summary>
    internal void EmitIdCases(LowBuilder e, int tid, List<(TypeDesc x, int id, Action body)> cases)
    {
        var gen = new List<(TypeDesc x, int id, Action body)>();
        foreach (var c in cases) if (RankGeneric(c.x)) gen.Add(c);
        bool grouped = gen.Count < 2;
        foreach (var c in cases)
        {
            if (!grouped && RankGeneric(c.x))
            {
                grouped = true;
                var bodies = new List<Action>(gen.Count);
                foreach (var g in gen) bodies.Add(g.body);
                var cls = SameCases(e, bodies, out int classes);
                for (int k = 0; k < classes; k++)
                {
                    int first = Array.IndexOf(cls, k);
                    var ids = new List<int>();
                    for (int j = 0; j < gen.Count; j++) if (cls[j] == k) ids.Add(gen[j].id);
                    EmitIdTest(e, tid, ids);
                    e.If(); gen[first].body(); e.End();
                }
                continue;
            }
            if (grouped && gen.Count >= 2 && RankGeneric(c.x)) continue;
            e.Get(tid); e.I32(c.id); e.Op(LOp.I32Eq); e.If(); c.body(); e.End();
        }
    }

    /// <summary>The largest rank .NET allows (CoreCLR's MAX_RANK).</summary>
    internal const int MaxArrayRank = 32;

    /// <summary>The ranks of the arrays that are not vectors reflection can make:
    /// a rank-taking creator (Array.CreateInstance with lengths, Type.MakeArrayType(int)) called from code outside CoreLib, or reachable by
    /// reflection (a MethodInfo.Invoke thunk of it) or as a function pointer (a ldftn outside CoreLib): the call's constant rank when the IL gives it, else every rank.
    /// CoreLib's own calls add nothing by themselves: their ranks come from what the program passes in (a SignatureArrayType the program made
    /// with MakeArrayType, counted at that call). `any` when some site's rank is not known.</summary>
    (SortedSet<int> Ranks, bool Any) ReflectedArrayRanks()
    {
        var ranks = new SortedSet<int>();
        bool any = false;
        // (with the fixed point, the ranks are its ArrayRank nodes (-1: not fixed), which the same sites declare (Lower/GeneratorNeeds.cs
        // MethodGeneratorNeeds): lowering reads the nodes)
        if (_flow != null)
        {
            foreach (var n in _flow.NodesOf<Il2Native.IL.Reach.Dataflow.GeneratedNode>())
                if (n is { Kind: Il2Native.IL.Reach.Dataflow.GenKind.ArrayRank, Key: int r } && _flow.IsLive(n)) { if (r < 0) any = true; else ranks.Add(r); }
            return (ranks, any);
        }
        foreach (var m in ArrayCreators())
            if (RankTaking(m) && _methodThunks.ContainsKey(m)) { any = true; if (s_traceCreatorSites) Console.Error.WriteLine($"array creator site: reflection thunk of {m}"); }
        var methods = new List<MethodDesc>(_functions.Keys);
        methods.AddRange(_why.Keys);
        foreach (var m in methods)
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

    static readonly bool s_traceCreatorSites = Environment.GetEnvironmentVariable("IL2NATIVE_TRACE_ARRAY_CREATORS") == "1";
    readonly System.Collections.Concurrent.ConcurrentDictionary<EcmaMethod, int[]> _creatorSites = new();

    /// <summary>A creator whose rank is an argument: Array.CreateInstance with lengths as arrays or as two or three ints, Type.MakeArrayType(int)
    /// (any override); CreateInstance(Type, int) makes a vector and CreateInstanceFromArrayType's rank is its array type's (made by one of these).</summary>
    static readonly bool s_anyMakeArrayType = Environment.GetEnvironmentVariable("IL2NATIVE_ANY_MAKE_ARRAY_TYPE") == "1";
    static bool RankTaking(MethodDesc m)
    {
        string name = m.GetName();
        if (name is not ("MakeArrayType" or "CreateInstance" or "GetType") || m.HasInstantiation) return false;
        var sig = m.Signature;
        if (name == "GetType") return IsTypeGetType(m);
        // (Type.MakeArrayType(int) and its overrides: an instance method taking the rank, not a helper of the same name that takes a type
        // (the compiler's own TypeSystemHelpers.MakeArrayType(TypeDesc) made every program that holds it make arrays of every rank))
        if (name == "MakeArrayType") return sig.Length == 1 && (s_anyMakeArrayType || !sig.IsStatic && sig[0].IsWellKnownType(WellKnownType.Int32));
        if ( m.OwningType is not MetadataType mt || mt.GetName() != "Array" || mt.GetNamespace() != "System") return false;
        return sig.Length >= 2 && (sig[1] is ArrayType || sig.Length >= 3 && sig[1].IsWellKnownType(WellKnownType.Int32));
    }

    /// <summary>Type.GetType(string, ...), any overload: an array name ("Pear[,]") makes its array (TypeInfo.GetTypeByName), so it is a rank-taking
    /// creator: a constant name gives its own ranks, any other every rank.</summary>
    static bool IsTypeGetType(MethodDesc m) => m.GetName() == "GetType" && !m.HasInstantiation && m.OwningType is MetadataType mt && mt.GetName() == "Type"
        && mt.GetNamespace() == "System" && m.Signature.IsStatic && m.Signature.Length >= 1 && m.Signature[0].IsString;

    /// <summary>The ranks of the arrays that are not vectors a type name asks for, generic arguments' included: `[*]` is 1, `[,]` 2, ...; `[]` is a
    /// vector (none). A rank .NET refuses (above 32) gives nothing (.NET's error).</summary>
    internal static IEnumerable<int> NameRanks(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] != '[') continue;
            int j = i + 1;
            if (j + 1 < name.Length && name[j] == '*' && name[j + 1] == ']') { yield return 1; continue; }
            int commas = 0;
            while (j < name.Length && name[j] == ',') { commas++; j++; }
            if (commas > 0 && j < name.Length && name[j] == ']' && commas + 1 <= MaxArrayRank) yield return commas + 1;
        }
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
            string? lastStr = null; // (a constant name just before Type.GetType: constants between, its other arguments, keep it)
            while (rd.HasNext)
            {
                if (targets.Contains(rd.Offset)) { lastConst = int.MinValue; lastLenArray = -1; lastStr = null; }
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
                if (op == Internal.IL.ILOpcode.ldstr) { lastStr = il.GetObject(rd.ReadILToken(), NotFoundBehavior.ReturnNull) as string; lastConst = int.MinValue; lastLenArray = -1; continue; }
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
                    if (callee is { } gt && IsTypeGetType(gt))
                    {
                        // (a constant name: its ranks, none for a name with no md array; else every rank)
                        bool known = op is not (Internal.IL.ILOpcode.ldftn or Internal.IL.ILOpcode.ldvirtftn) && lastStr != null;
                        if (known) list.AddRange(NameRanks(lastStr!)); else list.Add(-1);
                        if (s_traceCreatorSites) Console.Error.WriteLine($"array creator site: {em} -> {gt}: {(known ? "\"" + lastStr + "\" ranks " + string.Join(",", NameRanks(lastStr!)) : "rank any")}");
                    }
                    else if (callee is { } target && RankTaking(target))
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
                    lastConst = int.MinValue; lastStr = null;
                    continue;
                }
                // (an element of the lengths array (dup, ldc, stelem) keeps the size seen; anything else that is not a constant ends it)
                if (op is not (Internal.IL.ILOpcode.dup or Internal.IL.ILOpcode.stelem_i4 or Internal.IL.ILOpcode.ldtoken or Internal.IL.ILOpcode.ldloc_0 or Internal.IL.ILOpcode.ldloc_1
                    or Internal.IL.ILOpcode.ldloc_2 or Internal.IL.ILOpcode.ldloc_3 or Internal.IL.ILOpcode.ldloc_s or Internal.IL.ILOpcode.ldarg_0
                    or Internal.IL.ILOpcode.ldarg_1 or Internal.IL.ILOpcode.ldarg_2 or Internal.IL.ILOpcode.ldarg_3 or Internal.IL.ILOpcode.ldarg_s))
                    lastLenArray = -1;
                lastConst = int.MinValue; lastStr = null;
                rd.Skip(op);
            }
        }
        return _creatorSites.GetOrAdd(em, list.ToArray());
    }

    List<MethodDesc>? _arrayCreators;

    /// <summary>Array.CreateInstance, Array.CreateInstanceFromArrayType, RuntimeType.MakeArrayType and Type.GetType(string, ...), every overload.</summary>
    IEnumerable<MethodDesc> ArrayCreators()
    {
        if (System.Threading.Volatile.Read(ref _arrayCreators) is { } made) return made;
        // (made whole, then published: the engine's threads may ask at once, and each makes the same list)
        var l = new List<MethodDesc>();
        if (_ctx.SystemModule.GetType("System"u8, "Array"u8, throwIfNotFound: false) is MetadataType arr)
            foreach (var m in arr.GetMethods()) if (m.GetName() is "CreateInstance" or "CreateInstanceFromArrayType") l.Add(m);
        if (_ctx.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false) is MetadataType rt)
            foreach (var m in rt.GetMethods()) if (m.GetName() == "MakeArrayType") l.Add(m);
        if (_ctx.SystemModule.GetType("System"u8, "Type"u8, throwIfNotFound: false) is MetadataType ty)
            foreach (var m in ty.GetMethods()) if (IsTypeGetType(m)) l.Add(m);
        return System.Threading.Interlocked.CompareExchange(ref _arrayCreators, l, null) ?? l;
    }

    /// <summary>A round step (Assemblies.cs RequestArrayTypes): the arrays that are not vectors reflection can make. With canonical code, the
    /// program's arrays of __Canon of each such rank (the templates of made arrays); without, the exact arrays of the element types the program's
    /// reflection names. True: something was constructed.</summary>
    bool RequestArrayTemplates(IEnumerable<TypeDesc> elements)
    {
        if (s_traceCreatorSites) Console.Error.WriteLine("RequestArrayTemplates");
        // (a vector of a value type the program makes no array of: a made one over the universal array, Lower/UniversalArrays.cs)
        bool univ = UnivArraysForCreators();
        var (ranks, any) = ReflectedArrayRanks();
        bool made = false;
        void Make(TypeDesc at)
        {
            if (_constructed.Contains(at)) return;
            Constructed(at); Reflectable(at);
            made = true;
        }
        if (ranks.Count == 0 && !any) return univ;
        bool canon = CanonActive;
        // (a made array of a reference element: every rank the program can ask for)
        if (canon)
        {
            if (any) for (int r = 1; r <= MaxArrayRank; r++) Make(_ctx.CanonType.MakeArrayType(r));
            else foreach (int r in ranks) Make(_ctx.CanonType.MakeArrayType(r));
            // (a made md array of a value type: the universal md templates of those ranks, Lower/UniversalArrays.cs)
            var ur = new List<int>();
            if (any) for (int r = 1; r <= MaxArrayRank; r++) ur.Add(r); else ur.AddRange(ranks);
            if (UnivMdTemplatesFor(ur)) made = true;
        }
        // (the exact arrays of the elements the program names, those of value types always (no template holds them); an overload whose rank is
        // not fixed: the ranks .NET's own programs use, 1 (T[*], lower bounds) to 3)
        var exact = new SortedSet<int>(ranks);
        if (any) { exact.Add(1); exact.Add(2); exact.Add(3); }
        foreach (var t in new List<TypeDesc>(elements))
        {
            if (canon && !t.IsValueType) continue;
            foreach (int r in exact) Make(t.MakeArrayType(r));
        }
        return made || univ;
    }

    /// <summary>newobj of an array that is not a vector in shared code (`new T[n, m]`, the canonical form __Canon[,]): the constructor's arguments, then
    /// the exact array type's id (the lookup's); MdArrays.cs MdArrayCtor's shared form.</summary>
    internal LowFunction MdArrayCtorShared(ArrayType at, int nArgs)
    {
        Reflectable(at);
        return MdArrayCtor(at, nArgs, shared: true);
    }
}

// (FunctionLowering.NewObj's MdNew hook)
sealed partial class FunctionLowering
{
    /// <summary>FunctionLowering.NewObj's md-array hook: in shared code (the array type depends on a type argument: a lookup gives its exact id) the
    /// canonical constructor that stores the exact id; exact code keeps MdArrayCtor.</summary>
    partial void MdNew(FNode n, ArrayType mat, int argCount, ref bool done)
    {
        if (RdTypeOf(n) is not { } rdType) return;
        E.Get(RdTid(n, rdType));
        E.Call(C.MdArrayCtorShared(mat, argCount));
        done = true;
    }
}
