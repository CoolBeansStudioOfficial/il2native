#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Reach.Dataflow;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// Shared canonical code for the generic instances made at run time over reference types the compiler cannot name (SPEC 4.3), after
// NativeAOT (MIT, dotnet/runtime): the canonical form of a generic class, Repo<__Canon>, is compiled once (the template; ILCompiler.Compiler's
// CanonicalFormKind.Specific, its code is every reference instance's), and each instance made at run time is a type id above the program's
// own, recorded by Boundary/DynTypes.cs (System.Private.TypeLoader's TypeBuilder, EETypeCreator). Where NativeAOT's type loader reads the
// supertypes of an instance from its metadata, the compiler writes here, for each generic definition a template or an interface instance can
// come from, the definition's base and interfaces as expressions over its parameters (DynTypes.cs's spec blob).
//
// The objects of a template have a hidden word after their fields (IlContext.IsCanonTemplate) with the id of the exact type; the header's id is
// the template's, so dispatch, destroy, retain and the casts to the template need no table of the instances. What is exact (GetType, a test
// against a type that depends on the instance's arguments) asks rt.exact_tid.
public sealed partial class IlCompiler
{
    LowFunction? _exactTid;
    Blob? _canonInfo;
    readonly List<TypeDesc> _specDefs = [];
    readonly HashSet<TypeDesc> _specDefSet = [];
    readonly Dictionary<TypeDesc, List<int>> _specExprs = new();
    /// <summary>The generated function rt.exact_tid(object) -> the id of the object's exact type.</summary>
    internal LowFunction ExactTidFn => _exactTid ?? StandFn("rt.exact_tid", "rt.exact_tid", new LowSig([VK.I32], [VK.I32]), () => _exactTid ??= Module.AddFunction("rt.exact_tid", new LowSig([VK.I32], [VK.I32]))); // (in a job: at the join)
    internal Blob CanonInfoTable => _canonInfo ?? Stand("canon info", () => new Blob { Bytes = new byte[12], Align = 4 }, () => _canonInfo ??= DataBlob(new byte[12], 4)); // (in a job: at the join)

    readonly List<TypeDesc> _canonTemplateList = [];
    int _canonScan;
    LowFunction? _dynIsInst, _dynEntry, _dynForward, _runCctor, _programStatics;
    internal readonly LowGlobal CanonCtx = new("__canon_ctx", VK.I32, true, 0);
    bool _canonCtxAdded;
    /// <summary>The global the instance a static method of a template runs for is passed in (read at entry: DynTypes.RunCctor and the calls of shared code set it).</summary>
    internal LowGlobal CanonCtxGlobal() { if (!_canonCtxAdded && InJob) { Later(() => CanonCtxGlobal()); return CanonCtx; } if (!_canonCtxAdded) { _canonCtxAdded = true; Module.Globals.Add(CanonCtx); } return CanonCtx; }
    LowFunction RunCctorFn => _runCctor ?? StandFn("rt.run_cctor", "rt.run_cctor", new LowSig([VK.I32, VK.I32], []), () => _runCctor ??= Module.AddFunction("rt.run_cctor", new LowSig([VK.I32, VK.I32], []))); // (in a job: at the join)
    LowFunction ProgramStaticsFn => _programStatics ?? StandFn("rt.program_statics", "rt.program_statics", new LowSig([VK.I32, VK.I32], [VK.I32]), () => _programStatics ??= Module.AddFunction("rt.program_statics", new LowSig([VK.I32, VK.I32], [VK.I32]))); // (in a job: at the join)
    readonly HashSet<TypeDesc> _programThreadInstances = [];
    readonly List<TypeDesc> _programThreadStatic = [];
    LowFunction? _programThreadFn;
    /// <summary>rt.program_thread_statics(type): the calling thread's block of thread statics (references kind) of an instance the program makes itself; 0: none.</summary>
    LowFunction ProgramThreadStaticsFn => _programThreadFn ?? StandFn("rt.program_thread_statics", "rt.program_thread_statics", new LowSig([VK.I32], [VK.I32]), () => _programThreadFn ??= Module.AddFunction("rt.program_thread_statics", new LowSig([VK.I32], [VK.I32]))); // (in a job: at the join)
    LowFunction? _releaseDynBlock, _releaseDynThread;
    LowFunction ReleaseDynBlockFn => _releaseDynBlock ?? StandFn("rt.release_dyn_block", "rt.release_dyn_block", new LowSig([VK.I32, VK.I32], []), () => _releaseDynBlock ??= Module.AddFunction("rt.release_dyn_block", new LowSig([VK.I32, VK.I32], []))); // (in a job: at the join)
    /// <summary>A shared template's thread static is reached: the release of the blocks made for made instances, when a thread ends, is compiled.</summary>
    internal void NoteDynThreadStatics() { if (_releaseDynThread == null && InJob) { Later(NoteDynThreadStatics); return; } if (_releaseDynThread == null) { _releaseDynThread = FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "ReleaseThreadBlocks")); _ = ReleaseDynBlockFn; } }
    readonly Dictionary<TypeDesc, Blob?> _defVariance = new();

    /// <summary>The program can make instances at run time that only shared code serves: a generic definition reaches MakeGenericType (IL2NATIVE_CANONICAL=1).</summary>
    internal bool CanonActive
    {
        get
        {
            // (with the fixed point, its node (IlCompiler.CanonNode: marked by the made arrays' facet and the flow's step at the fixed point,
            // Dependencies.cs FixedPointSteps): lowering reads the node, not its own flow)
            if (_flow != null)
            {
                bool live = _flow.IsLive(CanonNode);
                if (live && !CanonKnown) NoteCanon(0, true);
                return live;
            }
            if (!CanonKnown && (Facts.Flow.OpenDefs.Count > 0 || Facts.Flow.OpenUnknownDef || Facts.Flow.OpenMethodDefs.Count > 0 || Facts.Flow.OpenUnknownMethod || MadeArraysWanted())) { NoteCanon(0, true); return true; }
            return CanonKnown;
        }
    }

    /// <summary>What one compilation learns about shared code: whether the program wants canonical code, the signatures of fat function
    /// pointers, the templates whose statics shared code reaches, the instances the program has statics of. A field of the compilation
    /// (CanonShared), handed to each compiler it makes (CarryOver). The fat signatures are the scan's (Dependencies.cs NoteFatSignatures), frozen
    /// before the jobs (PreCreate): a job reads them and adds none (one it would add is the scan's gap). The owners are sets the jobs add to
    /// and only the generated parts read, through Sorted (a set's union does not depend on the order of its adds; its reading is in key
    /// order, ME-C.1).</summary>
    internal sealed class CanonState
    {
        internal bool Known;
        /// <summary>Set by PreCreate: the fat signatures are final.</summary>
        internal bool Frozen;
        internal HashSet<string>? FatSigs;
        internal HashSet<TypeDesc>? RdOwners, StaticOwners;
        internal readonly object Lock = new();
    }

    /// <summary>The compilation's state of shared code (CarryOver hands it on; Threads.cs makes a fresh one at the start of a compilation).</summary>
    internal CanonState CanonShared = new();

    /// <summary>A set of the canonical state's owners in key order (the type's name; the generated parts read them so).</summary>
    static List<TypeDesc> Sorted(HashSet<TypeDesc>? set) => set == null ? [] : set.OrderBy(t => t.ToString(), StringComparer.Ordinal).ToList();

    // (the names the rest of the compiler uses: FunctionLowering adds and reads)
    /// <summary>The wasm signatures of the static methods whose function pointers shared code makes (fat pointers): only a calli of one of them tests the pointer's tag.</summary>
    HashSet<string>? CanonFatSigs => CanonShared.FatSigs;
    /// <summary>The templates whose statics shared code reaches (their instances made by the program must be found by the interner: constructed, reflectable, in the instance table).</summary>
    HashSet<TypeDesc>? CanonRdOwners => CanonShared.RdOwners;
    /// <summary>The generic instances the program has statics of (with shared canonical code in the program): the interner must find them, so the program's statics and a made instance's are one.</summary>
    HashSet<TypeDesc>? CanonStaticOwners => CanonShared.StaticOwners;
    void NoteStaticOwner(TypeDesc owner)
    {
        if (CanonKnown && owner is MetadataType { HasInstantiation: true, IsGenericDefinition: false, IsValueType: false } && !owner.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !owner.IsCanonicalSubtype(CanonicalFormKind.Any))
            NoteCanon(3, owner);
    }
    internal void NoteRdOwner(TypeDesc t) => NoteCanon(2, t);
    internal static string SigKey(LowSig t) => string.Join(",", t.Params) + ">" + string.Join(",", t.Results);
    internal void NoteFatSig(LowSig t) => NoteCanon(1, SigKey(t));
    /// <summary>The scan's note of the same fact (Dependencies.cs NoteFatSignatures): a function pointer to m is made fat.</summary>
    internal void NoteFatSigOf(MethodDesc m) => NoteFatSig(Sig(m));
    internal bool FatSigPossible(LowSig t) { var c = CanonShared; lock (c.Lock) return c.FatSigs != null && c.FatSigs.Contains(SigKey(t)); }

    /// <summary>One add (sets: 0 Known (key: true), 1 FatSigs (key: SigKey), 2 RdOwners, 3 StaticOwners (key: the TypeDesc)), under the
    /// state's lock. A fat signature after the freeze that the scan did not note is the scan's gap (a calli of it would not test the tag).</summary>
    void NoteCanon(int set, object key)
    {
        var c = CanonShared;
        lock (c.Lock)
            switch (set)
            {
                case 0: c.Known = true; break;
                case 1:
                    if (c.Frozen) { if (c.FatSigs == null || !c.FatSigs.Contains((string)key)) Require(new Il2Native.IL.Reach.Dataflow.KeyNode("fat signature " + key), "fat signature"); break; }
                    (c.FatSigs ??= []).Add((string)key); break;
                case 2: (c.RdOwners ??= []).Add((TypeDesc)key); break;
                case 3: (c.StaticOwners ??= []).Add((TypeDesc)key); break;
                default: throw new System.ArgumentOutOfRangeException(nameof(set));
            }
    }

    /// <summary>Set once the program is found to want canonical code.</summary>
    bool CanonKnown => CanonShared.Known;

    /// <summary>The templates the program constructs (Repo&lt;__Canon&gt;).</summary>
    IReadOnlyList<TypeDesc> CanonTemplates => _canonTemplateList;

    /// <summary>With a template constructed: the C# half (Boundary/DynTypes.cs) compiled, the definitions' supertype expressions made, and every
    /// type they name given an id (the ids are final after the rounds). A round step: ResolveDispatch's fixed point.</summary>
    bool RequestDynTypes()
    {
        if (!CanonActive) return false;
        bool any = false;
        // (the templates whose statics shared code reaches, found while an earlier round lowered: constructed, so the program's own instances of them are found by the interner)
        foreach (var o in Sorted(CanonRdOwners))
                if (!_constructed.Contains(o)) { Constructed(o); any = true; }
        for (; _canonScan < _constructedOrder.Count; _canonScan++)
        {
            var t = _constructedOrder[_canonScan];
            if (!IlContext.IsCanonTemplate(t) && !IlContext.IsUniversalTemplate(t)) continue; // (universal templates are templates too: their made instances get rows, records and the static constructor flag)
            _canonTemplateList.Add(t); if (s_traceCanon) System.Console.Error.WriteLine("canon template: " + t);
            Reflectable(t);
            any = true;
        }
        // (a generic method made over __Canon: the argument ids of its entry name __Canon)
        if ((Facts.Flow.OpenMethodDefs.Count > 0 || Facts.Flow.OpenUnknownMethod) && !_typeIds.ContainsKey(_ctx.CanonType)) { TypeId(_ctx.CanonType); Reflectable(_ctx.CanonType); any = true; }
        if (_canonTemplateList.Count == 0 && !MadeArraysWanted() && !MadePointersWanted) return any;
        if (_dynEntry == null)
        {
            _dynEntry = FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "Entry"));
            _dynForward = FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "Forward"));
            _dynIsInst = FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "IsInstance"));
            _ = ExactTidFn; _ = CanonInfoTable;
            _ = RunCctorFn; _ = ProgramStaticsFn;
            FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "Unsupported")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "StaticBase")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "EnsureStatics")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "LookupOn"));
            // (__Canon has an id: the arguments of a template name it)
            TypeId(_ctx.CanonType); Reflectable(_ctx.CanonType);
            // (the array of __Canon: the template of every array type made at run time)
            _canonArrayType = _ctx.CanonType.MakeArrayType();
            Constructed(_canonArrayType); Reflectable(_canonArrayType);
            _arrayStore = FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "ArrayStore"));
            FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "NewDynArray")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "CloneArray")); FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "ArrayFor"));
            any = true;
        }
        // (the template of the pointer types made at run time, __Canon*, which no program names, and of their vectors, __Canon*[]: four-byte
        // elements that hold no reference, a template array like a shared generic struct's (CanonArrayTemplates), never __Canon[]'s)
        if (MadePointersWanted && _canonPointerType == null)
        {
            _canonPointerType = _ctx.CanonType.MakePointerType();
            TypeId(_canonPointerType); Reflectable(_canonPointerType);
            NoteCanonStructArray((ArrayType)_canonPointerType.MakeArrayType());
            any = true;
        }
        // (the static constructors the generated parts call: a template's, and those of the instances of its definition the program makes)
        foreach (var t in _canonTemplateList)
            if (t.GetStaticConstructor() is { } cc && !_functions.ContainsKey(cc)) { FunctionFor(cc); any = true; }
        {
            var defs = _canonTemplateList.Select(c => c.GetTypeDefinition()).ToHashSet();
            foreach (var t in _constructedOrder.Concat(Sorted(CanonStaticOwners)).Distinct().ToList())
                if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } && !IlContext.IsCanonTemplate(t) && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && defs.Contains(t.GetTypeDefinition()))
                {
                    if (t.GetStaticConstructor() is { } sc && !_functions.ContainsKey(sc)) { FunctionFor(sc); any = true; }
                    // (its thread statics, for shared code that runs for it: its blocks exist before the thread-local layout)
                    if (_programThreadInstances.Add(t) && ((MetadataType)t).GetFields().Any(f => f.IsStatic && f.IsThreadStatic && !f.IsLiteral)) { _programThreadStatic.Add(t); NoteProgramThreadStatics(t); any = true; }
                }
        }
        // (the shared generic structs the program has types of: a made instance's record finds its template among them)
        foreach (var t in _types.ToList())
            if (IlContext.IsCanonStruct(t) && !_canonStructList.Contains(t)) { _canonStructList.Add(t); Reflectable(t); TypeId(t.GetTypeDefinition()); Reflectable(t.GetTypeDefinition()); any = true; }
        // (the instances the program makes of a definition with a template are types a made instance can be asked to be: they have names and arguments)
        foreach (var t in _types.ToList())
            if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false, IsValueType: false } mi && !mi.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any)
                && _canonTemplateList.Any(c => c.GetTypeDefinition() == mi.GetTypeDefinition()) && !_reflectable.Contains(t)) { Reflectable(t); any = true; }
        // (the instances the program has statics of, of a definition with a template: found by the interner, as the made instances' statics are the program's)
        foreach (var o in Sorted(CanonStaticOwners))
                if (_canonTemplateList.Any(c => c.GetTypeDefinition() == o.GetTypeDefinition()) && !_reflectable.Contains(o)) { TypeId(o); Reflectable(o); any = true; }
        // (the definitions: each template's, and the generic types its supertypes name)
        for (int i = 0; i < _canonTemplateList.Count || _specQueue.Count > 0;)
        {
            if (_specQueue.Count == 0) { SpecOf(_canonTemplateList[i].GetTypeDefinition()); i++; continue; }
            var d = _specQueue.Dequeue();
            SpecOf(d);
            any = true;
        }
        // (the instances the program makes of a generic type a template's base or interfaces name (IEnumerable<Person> for Iter<__Canon>): the interner must find them, so a made
        // instance's interface and the type a cast asks for are one id)
        if (_specDefs.Count > 0)
        {
            var named = _specDefs.ToHashSet();
            foreach (var t in _types.ToList())
                if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } si && !si.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any)
                    && named.Contains(si.GetTypeDefinition()) && !_reflectable.Contains(t)) { if (s_traceCanon) System.Console.Error.WriteLine("spec instance reflectable: " + t); Reflectable(t); any = true; }
        }
        return any;
    }

    readonly Queue<TypeDesc> _specQueue = new();

    /// <summary>The expression of a type over a definition's parameters: 0 parameter [index], 1 constant [id], 2 instance [definition id, count,
    /// expressions...], 3 array [expression]. A definition it names has a spec too.</summary>
    void Expr(TypeDesc t, List<int> o, Dictionary<int, TypeDesc> consts)
    {
        if (t is GenericParameterDesc { Kind: GenericParameterKind.Type } gp) { o.Add(0); o.Add(gp.Index); return; }
        // (a definition's own parameter as a signature gives it, `!0` in IEnumerable<!0>: the same parameter)
        if (t is SignatureTypeVariable sv) { o.Add(0); o.Add(sv.Index); return; }
        if (t is SignatureMethodVariable mv) { o.Add(5); o.Add(mv.Index); return; }
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
        {
            if (t is ArrayType { IsSzArray: true } at) { o.Add(3); Expr(at.ElementType, o, consts); return; }
            if (t is ArrayType { IsSzArray: false } mat) { o.Add(6); o.Add(mat.Rank); Expr(mat.ElementType, o, consts); return; }
            if (t is MetadataType { HasInstantiation: true } mt)
            {
                var def = mt.GetTypeDefinition();
                NoteSpecDef(def);
                o.Add(2); o.Add(-1 - consts.Count); consts[-1 - consts.Count] = def; // (the definition's id, final later)
                o.Add(mt.Instantiation.Length);
                for (int i = 0; i < mt.Instantiation.Length; i++) Expr(mt.Instantiation[i], o, consts);
                return;
            }
        }
        TypeId(t); Reflectable(t);
        o.Add(1); o.Add(-1 - consts.Count); consts[-1 - consts.Count] = t;
    }

    void NoteSpecDef(TypeDesc def)
    {
        TypeId(def); Reflectable(def);
        if (!_specDefSet.Contains(def) && !_specQueue.Contains(def)) _specQueue.Enqueue(def);
    }

    // (the spec of a definition: its base, then its interfaces, as expressions; ids are placeholders -1-k for consts[k], filled when the ids are final)
    readonly Dictionary<TypeDesc, (List<int> Words, Dictionary<int, TypeDesc> Consts)> _specs = new();

    void SpecOf(TypeDesc def)
    {
        if (!_specDefSet.Add(def)) return;
        _specDefs.Add(def);
        TypeId(def); Reflectable(def);
        var consts = new Dictionary<int, TypeDesc>();
        var w = new List<int>();
        // (the id, the parameter count, the variance blob are written when the ids are final)
        var bt = def.BaseType;
        if (bt == null || bt.IsObject) w.Add(4); else Expr(bt, w, consts);
        var ifs = def.RuntimeInterfaces.ToList();
        w.Add(ifs.Count);
        foreach (var it in ifs) Expr(it, w, consts);
        _specs[def] = (w, consts);
    }

    readonly Dictionary<TypeDesc, Blob?> _rdBlobs = new();
    readonly List<(Blob Blob, List<int> Words, Dictionary<int, TypeDesc> Consts)> _rdPendingBlobs = [];

    /// <summary>The type expression of a runtime-determined type, as a blob the lookup evaluates over the arguments of the instance it is asked of (null: it
    /// depends on a generic method's parameter, not lowered yet).</summary>
    internal Blob? RdExpression(TypeDesc t)
    {
        if (_rdBlobs.TryGetValue(t, out var b)) return b;
        // (in a job: whether it is expressible is the type's shape alone; the blob a stand-in, made at the join)
        if (InJob) return RdExpressible(t) ? Stand(("rd expression", t), () => new Blob { Bytes = new byte[4], Align = 4 }, () => RdExpression(t)!) : null;
        var w = new List<int>();
        var consts = new Dictionary<int, TypeDesc>();
        Blob? result = null;
        if (RdExpr(t, w, consts)) { result = DataBlob(new byte[4 * w.Count], 4); _rdPendingBlobs.Add((result, w, consts)); }
        return _rdBlobs[t] = result;
    }

    /// <summary>RdExpr's answer without its notes (a job's question: RdExpression).</summary>
    static bool RdExpressible(TypeDesc t)
    {
        if (t is RuntimeDeterminedType) return true;
        if (!t.IsRuntimeDeterminedSubtype) return true;
        if (t is ArrayType at) return RdExpressible(at.ElementType);
        if (t is not MetadataType { HasInstantiation: true } mt) return false;
        for (int i = 0; i < mt.Instantiation.Length; i++) if (!RdExpressible(mt.Instantiation[i])) return false;
        return true;
    }

    bool RdExpr(TypeDesc t, List<int> o, Dictionary<int, TypeDesc> consts)
    {
        if (t is RuntimeDeterminedType r)
        {
            var d = r.RuntimeDeterminedDetailsType;
            o.Add(d.Kind == GenericParameterKind.Type ? 0 : 5); o.Add(d.Index);
            return true;
        }
        if (t.IsRuntimeDeterminedSubtype)
        {
            if (t is ArrayType { IsSzArray: true } at) { o.Add(3); return RdExpr(at.ElementType, o, consts); }
            if (t is ArrayType { IsSzArray: false } mat) { o.Add(6); o.Add(mat.Rank); return RdExpr(mat.ElementType, o, consts); }
            if (t is not MetadataType { HasInstantiation: true } mt) return false;
            var def = mt.GetTypeDefinition();
            NoteSpecDef(def);
            int k = -1 - consts.Count;
            consts[k] = def;
            o.Add(2); o.Add(k); o.Add(mt.Instantiation.Length);
            for (int i = 0; i < mt.Instantiation.Length; i++) if (!RdExpr(mt.Instantiation[i], o, consts)) return false;
            return true;
        }
        TypeId(t); Reflectable(t);
        int c = -1 - consts.Count;
        consts[c] = t;
        o.Add(1); o.Add(c);
        return true;
    }

    // ---- IL2NATIVE_INST_CHECK=1: what Reach/Dataflow/Instantiation.cs declares for the shared code lowered is what lowering made
    // (no dependency the engine would mark that lowering does not need: the size side of the scanner-vs-codegen check)

    internal static readonly bool InstCheck = System.Environment.GetEnvironmentVariable("IL2NATIVE_INST_CHECK") == "1";
    readonly List<(string From, DepNode Node, DepNode? Condition, string Reason)> _instDeclared = [];
    internal int InstChecked;

    sealed class ListSink(List<(string, DepNode, DepNode?, string)> into, string from) : IDepSink
    {
        public void Static(DepNode target, string reason) { lock (into) into.Add((from, target, null, reason)); }
        public void Conditional(DepNode condition, DepNode target, string reason) { lock (into) into.Add((from, target, condition, reason)); }
        public void Contribute(Cell c, Il2Native.IL.Reach.Val v) { }
        public void ContributeTypes(Cell c, TypeSet t) { }
        public void Add(Cell c, object member) { }
    }

    /// <summary>A shared method's body as lowering lowers it: what the source declares for it, checked when the ids are final.</summary>
    internal void NoteInstDeclared(FBody body)
    {
        // (in a job: listed at the join, in the job's order)
        var mine = new List<(string, DepNode, DepNode?, string)>();
        InstantiationSource.DeclaredBy(body, new ListSink(mine, body.Method.ToString()!));
        Later(() => _instDeclared.AddRange(mine));
        System.Threading.Interlocked.Increment(ref InstChecked);
    }

    bool Made(DepNode n) => n switch
    {
        RuntimeHelperNode h => _functions.ContainsKey(h.Helper),
        MethodNode m => _functions.ContainsKey(m.Method),
        ConstructedNode c => _constructed.Contains(c.Type),
        GeneratedNode { Key: CanonSpec sp } => _specDefSet.Contains(sp.Definition),
        GeneratedNode { Kind: GenKind.ReflectionRecord, Key: TypeDesc t } => _typeIds.ContainsKey(t) && _reflectable.Contains(t),
        GeneratedNode { Kind: GenKind.Statics, Key: TypeDesc t } => _programThreadStatic.Contains(t),
        _ => true,
    };

    void CheckInstDeclared()
    {
        if (!InstCheck) return;
        var src = new InstantiationSource(_ => null);
        var sink = new ListSink(_instDeclared, "parts");
        foreach (var t in new List<TypeDesc>(_constructed)) { var cn = new ConstructedNode(t); if (src.Handles(cn)) src.Dependencies(cn, null!, sink); }
        foreach (var d in new List<TypeDesc>(_specDefs)) src.Dependencies(InstantiationSource.Spec(d), null!, sink);
        var bad = new List<string>();
        var seen = new HashSet<string>();
        foreach (var x in _instDeclared)
            if ((x.Condition == null || Made(x.Condition)) && !Made(x.Node) && $"{x.From}: {x.Node} ({x.Reason})" is var line && seen.Add(line)) bad.Add(line);
        System.Console.Error.WriteLine($"inst-check: {InstChecked} shared bodies, {_instDeclared.Count} declared, {bad.Count} not made");
        for (int i = 0; i < bad.Count && i < 40; i++) System.Console.Error.WriteLine("inst-check: declared but not made: " + bad[i]);
    }

    /// <summary>The canonical blob and the spec blob, when the ids are final (EmitTypeTables).</summary>
    void FillCanonInfo(System.Func<TypeDesc, int> final, int count)
    {
        CheckInstDeclared();
        FillDictLayouts(final);
        foreach (var (blob, words, consts) in _rdPendingBlobs) blob.Bytes = [.. words.SelectMany(x => System.BitConverter.GetBytes(x < 0 && consts.TryGetValue(x, out var ct) ? final(ct) : x))];
        if (_canonInfo == null) return;
        var b = new List<byte>();
        void W(int v) => b.AddRange(System.BitConverter.GetBytes(v));
        W(count);
        W(_typeIds.ContainsKey(_ctx.CanonType) ? final(_ctx.CanonType) : -1);
        var templates = CanonTemplates.Concat(_canonStructList).Where(t => _typeIds.ContainsKey(t) && _typeIds.ContainsKey(t.GetTypeDefinition())).ToList();
        W(templates.Count);
        foreach (var t in templates)
        {
            var dt = (DefType)t;
            W(final(t.GetTypeDefinition())); W(final(t)); W(t.IsValueType ? 0 : IlContext.HiddenIdOffset(dt));
            // (a universal template's statics are laid out by each made instance, DynLayout.StaticAddress: no blocks here)
            bool univ = IlContext.IsUniversalTemplate(t);
            W(univ ? 0 : dt.NonGCStaticFieldSize.AsInt); W(univ ? 0 : dt.GCStaticFieldSize.AsInt); W(t.GetStaticConstructor() != null ? 1 : 0); W(univ ? 0 : dt.ThreadNonGcStaticFieldSize.AsInt); W(univ ? 0 : dt.ThreadGcStaticFieldSize.AsInt);
        }
        W(_specDefs.Count);
        foreach (var def in _specDefs)
        {
            var (words, consts) = _specs[def];
            W(final(def)); W(def.Instantiation.Length);
            // (the variance blob's address is written as a relocation below)
            b.AddRange(new byte[4]);
            foreach (var x in words) W(x < 0 && consts.TryGetValue(x, out var ct) ? final(ct) : x);
        }
        var relocs = new List<(int, IAddress)>();
        // (a spec's variance word: found by walking the written blob once more)
        int p = 12 + 32 * templates.Count + 4;
        foreach (var def in _specDefs)
        {
            if (VarianceBlobOfDefinition(def) is { } vb) relocs.Add((p + 8, vb));
            p += 12;
            p = SkipExprBytes(b, p);
            int ni = System.BitConverter.ToInt32(b.ToArray(), p); p += 4;
            for (int i = 0; i < ni; i++) p = SkipExprBytes(b, p);
        }
        _canonInfo.Bytes = [.. b];
        _canonInfo.Relocs = relocs;
    }

    static int SkipExprBytes(List<byte> b, int p)
    {
        int tag = System.BitConverter.ToInt32(b.ToArray(), p); p += 4;
        switch (tag)
        {
            case 0: case 1: return p + 4;
            case 2: { p += 4; int n = System.BitConverter.ToInt32(b.ToArray(), p); p += 4; for (int i = 0; i < n; i++) p = SkipExprBytes(b, p); return p; }
            case 3: return SkipExprBytes(b, p);
            case 6: return SkipExprBytes(b, p + 4);
            default: return p;
        }
    }

    /// <summary>The variance blob an instance of the definition has (what VarianceBlob makes of an instance), made from the definition.</summary>
    Blob? VarianceBlobOfDefinition(TypeDesc def)
    {
        if (_defVariance.TryGetValue(def, out var cached)) return cached;
        return _defVariance[def] = MakeVarianceBlobOfDefinition(def);
    }

    Blob? MakeVarianceBlobOfDefinition(TypeDesc def)
    {
        if (!def.HasInstantiation) return null;
        var vs = new int[def.Instantiation.Length];
        bool any = false;
        for (int i = 0; i < vs.Length; i++)
        {
            var v = ((GenericParameterDesc)def.Instantiation[i]).Variance;
            vs[i] = (v & GenericVariance.Covariant) != 0 ? 1 : (v & GenericVariance.Contravariant) != 0 ? 2 : 0;
            any |= vs[i] != 0;
        }
        if (!any) return null;
        if (!_varianceKeys.TryGetValue(def, out var key)) _varianceKeys[def] = key = _varianceKeys.Count + 1;
        return DataBlob([.. System.BitConverter.GetBytes(key), .. System.BitConverter.GetBytes(vs.Length), .. vs.SelectMany(System.BitConverter.GetBytes)], 4);
    }

    /// <summary>rt.run_cctor(template, instance): the template's static constructor, its lookups answering for the instance; rt.program_statics(type, kind):
    /// the statics block of an instance of a template's definition the program makes (its initializer run).</summary>
    void EmitStaticsSupport(System.Func<TypeDesc, int> final)
    {
        if (_runCctor != null)
        {
            var e = new LowBuilder(_runCctor);
            foreach (var t in CanonTemplates.Where(x => _typeIds.ContainsKey(x) && x.GetStaticConstructor() != null))
            {
                e.Get(0); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
                e.Get(1); e.GSet(CanonCtxGlobal()); e.Call(FunctionFor(t.GetStaticConstructor()!)); e.Return();
                e.End();
            }
            e.Unreachable();
        }
        // (the thread-static blocks of made instances, released when a thread ends: the references of each template's thread-static fields)
        if (_releaseDynBlock != null)
        {
            var e = new LowBuilder(_releaseDynBlock);
            foreach (var t in CanonTemplates.Where(x => _typeIds.ContainsKey(x)))
            {
                var fields = ((MetadataType)t).GetFields().Where(f => f.IsStatic && f.IsThreadStatic && !f.IsLiteral && (Kinds.Of(f.FieldType) == VK.Ref || Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType))).ToList();
                if (fields.Count == 0) continue;
                e.Get(0); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
                foreach (var f in fields)
                {
                    int off = f.Offset.AsInt;
                    if (Kinds.Of(f.FieldType) == VK.Ref)
                    {
                        int old = e.AddLocal(VK.I32);
                        e.Get(1); e.Load(LOp.I32Load, off); e.Set(old);
                        e.Get(1); e.I32(0); e.Store(LOp.I32Store, off);
                        e.Get(old); e.Call(Rt.Release);
                    }
                    else { e.Get(1); e.I32(off); e.Op(LOp.I32Add); e.Call(Rt.ReleaseStruct(f.FieldType)); }
                }
                e.End();
            }
        }
        if (_programThreadFn != null)
        {
            var e = new LowBuilder(_programThreadFn);
            foreach (var t in _programThreadStatic.Where(x => _typeIds.ContainsKey(x)))
            {
                e.Get(0); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
                CctorCheck(e, t);
                if (ThreadBuild) { int idx = TlsBlockFor(t, 3); e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[idx])); e.Op(LOp.I32Add); }
                else e.I32Addr(StaticBlock(t, 3));
                e.Return();
                e.End();
            }
            e.I32(0);
        }
        if (_programStatics != null)
        {
            var e = new LowBuilder(_programStatics);
            var defs = CanonTemplates.Select(t => t.GetTypeDefinition()).ToHashSet();
            foreach (var t in _constructedOrder.Concat(Sorted(CanonStaticOwners)).Distinct().ToList())
            {
                if (t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false } || IlContext.IsCanonTemplate(t) || t.IsCanonicalSubtype(CanonicalFormKind.Any) || !defs.Contains(t.GetTypeDefinition())) continue;
                var dt = (DefType)t;
                e.Get(0); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
                CctorCheck(e, t);
                for (int kind = 0; kind < 2; kind++)
                {
                    int size = kind == 0 ? dt.NonGCStaticFieldSize.AsInt : dt.GCStaticFieldSize.AsInt;
                    if (size <= 0) continue;
                    e.Get(1); e.I32(kind); e.Op(LOp.I32Eq); e.If(); e.I32Addr(StaticBlock(t, kind)); e.Return(); e.End();
                }
                e.I32(0); e.Return();
                e.End();
            }
            e.I32(0);
        }
    }

    /// <summary>rt.exact_tid(object): the header's id, or a template's hidden word.</summary>
    void EmitExactTid(System.Func<TypeDesc, int> final)
    {
        if (_exactTid == null) return;
        var e = new LowBuilder(_exactTid);
        int tid = e.AddLocal(VK.I32);
        e.Get(0); e.Load(LOp.I32Load, 4); e.Set(tid);
        foreach (var t in CanonTemplates.Where(x => _typeIds.ContainsKey(x)))
        {
            e.Get(tid); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
            e.Get(0); e.Load(LOp.I32Load, IlContext.HiddenIdOffset((DefType)t)); e.Return();
            e.End();
        }
        bool arraysDone = false;
        EmitMadeArrayExactTidHook(e, tid, final, ref arraysDone);
        // (a made array: its exact id is the word after its elements)
        if (!arraysDone)
            foreach (var (cat, es) in CanonArrayTemplates())
            {
                e.Get(tid); e.I32(final(cat)); e.Op(LOp.I32Eq); e.If();
                e.Get(0); e.Get(0); e.Load(LOp.I32Load, 12); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Load(LOp.I32Load, 16); e.Return();
                e.End();
            }
        e.Get(tid);
    }

    /// <summary>Kinds of type tables a made instance answers itself (DynTypes.Entry's numbers); the others are its template's or definition's.</summary>
    static int DynKind(string kind) => kind switch { "name" => 0, "base" => 1, "interfaces" => 2, "generic_args" => 3, "variance" => 4, "flags2" => 5, "short_name" => 6, "element" => 7, "namespace" => 8, "array_of" => 9, "pointer_of" => 10, "assembly" => 11, _ => -1 };

    /// <summary>The program's array of __Canon: the template of the arrays of made instances and of reference types the program makes no arrays of.</summary>
    TypeDesc? _canonArrayType;
    /// <summary>The program's __Canon*: the template of the pointer types made at run time (DynPointers.cs), once MakePointerType is reached.</summary>
    TypeDesc? _canonPointerType;
    /// <summary>MakePointerType is reached (its table is asked for).</summary>
    bool MadePointersWanted => _typeTables.ContainsKey("pointer_of");
    readonly List<ArrayType> _canonStructArrays = [];
    readonly List<TypeDesc> _canonStructList = [];

    /// <summary>The program's arrays of shared generic structs (Entry&lt;__Canon,int&gt;[]): template arrays like the array of __Canon, with their elements' own size.</summary>
    /// <summary>The templates that serve a slot of a generic type over reference arguments (IEnumerable&lt;Person&gt;.GetEnumerator): a made instance is a template's object, whose
    /// type implements the canonical form of the slot's owner (IEnumerable&lt;__Canon&gt;), so the slot's dispatch has the template as a case, with the canonical slot's implementation.</summary>
    IEnumerable<(TypeDesc Template, MethodDesc Slot, TypeDesc[]? MethodArgs)> TemplateDispatch(MethodDesc slot)
    {
        if (!CanonActive || _canonTemplateList.Count == 0 || slot.IsGenericMethodDefinition || slot.OwningType is not InstantiatedType owner
            || owner.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) yield break;
        // (the answer kept per slot and brought up to date with the types constructed and the templates made since: both lists only
        // grow, and each one's part of the answer is its own, in the lists' order. Asked for every slot in each ResolveDispatch and
        // twice more per stub in the late generation, the walk over every constructed type was 85 ms of f449's lower parts)
        // (the late generation asks from its pooled stub jobs: the memo table and each answer's growth under one lock, and the answer
        // handed out as a copy taken under it)
        (TypeDesc Template, MethodDesc Slot, TypeDesc[]? MethodArgs)[] answer;
        lock (_templateDispatch) answer = TemplateDispatchNow(slot, owner);
        foreach (var x in answer) yield return x;
    }

    (TypeDesc Template, MethodDesc Slot, TypeDesc[]? MethodArgs)[] TemplateDispatchNow(MethodDesc slot, InstantiatedType owner)
    {
        if (!_templateDispatch.TryGetValue(slot, out var memo))
        {
            memo = new TemplateDispatchMemo();
            if (owner.IsCanonicalSubtype(CanonicalFormKind.Any)) memo.Canonical = true;
            else if (owner.ConvertToCanonForm(CanonicalFormKind.Specific) is not InstantiatedType canonOwner || canonOwner == owner) memo.None = true;
            else
            {
                memo.CanonOwner = canonOwner;
                memo.CanonSlot = _ctx.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), canonOwner);
                if (slot.HasInstantiation)
                {
                    // (a generic virtual method: the template's body is the canonical instantiation over __Canon, the arguments (reference types) told by the context record)
                    if (slot.Instantiation.Length > 3 || Enumerable.Range(0, slot.Instantiation.Length).Any(i => slot.Instantiation[i].IsValueType || slot.Instantiation[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))) memo.None = true;
                    else
                    {
                        memo.MethodArgs = Enumerable.Range(0, slot.Instantiation.Length).Select(i => slot.Instantiation[i]).ToArray();
                        memo.CanonSlot = _ctx.GetInstantiatedMethod(memo.CanonSlot, new Instantiation(memo.MethodArgs.Select(_ => (TypeDesc)_ctx.CanonType).ToArray()));
                    }
                }
            }
            _templateDispatch[slot] = memo;
        }
        if (memo.None) return [];
        var list = memo.List;
        if (memo.Canonical)
        {
            // (a slot of a canonical interface or base (ICollection<__Canon>.Count), called by shared code: its receiver may be an object of an exact type the program makes (a Person[], a
            // List<Person>), whose interface (ICollection<Person>) has the canonical form of the slot's owner: that type's implementation of the exact slot is a case of the stub)
            if (slot.HasInstantiation) return [];
            for (int n = _constructedOrder.Count; memo.UpTo < n; memo.UpTo++)
            {
                var x = _constructedOrder[memo.UpTo];
                if (x.IsCanonicalSubtype(CanonicalFormKind.Any) || x.IsInterface) continue;
                foreach (var b in ExactSupertypesOf(x))
                    if (b is InstantiatedType bi && bi != owner && bi.GetTypeDefinition() == owner.GetTypeDefinition() && bi.ConvertToCanonForm(CanonicalFormKind.Specific) == owner)
                        list.Add((x, _ctx.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), bi), null));
            }
        }
        else
            for (int n = _canonTemplateList.Count; memo.UpTo < n; memo.UpTo++)
                if (_canonTemplateList[memo.UpTo] is var t && t.CanCastTo(memo.CanonOwner!)) list.Add((t, memo.CanonSlot!, memo.MethodArgs));
        // (the answer as it stands when asked: what is added to it while the caller walks is not seen, as the copy of the lists was not)
        return list.ToArray();
    }

    sealed class TemplateDispatchMemo
    {
        public bool None, Canonical;
        public InstantiatedType? CanonOwner;
        public MethodDesc? CanonSlot;
        public TypeDesc[]? MethodArgs;
        /// <summary>How much of the list read (the constructed types, or the templates) is in the answer.</summary>
        public int UpTo;
        public readonly List<(TypeDesc Template, MethodDesc Slot, TypeDesc[]? MethodArgs)> List = [];
    }
    readonly Dictionary<MethodDesc, TemplateDispatchMemo> _templateDispatch = new();

    static IEnumerable<TypeDesc> ExactSupertypesOf(TypeDesc x)
    {
        foreach (var i in x.RuntimeInterfaces) yield return i;
        for (var b = x.BaseType; b != null; b = b.BaseType) yield return b;
    }

    /// <summary>Sets the context global to the record of a generic method's instantiation over these reference types (up to three), as a call site of shared code does.</summary>
    void EmitMethodContext(LowBuilder e, TypeDesc[] args)
    {
        foreach (var a in args) { TypeId(a); Reflectable(a); }
        e.I32(-1); e.I32(args.Length);
        for (int j = 0; j < 3; j++) { if (j < args.Length) e.Tid(TypeId(args[j])); else e.I32(-1); }
        e.I32(0);
        e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "DynTypes", "MethodContext")));
        e.GSet(CanonCtxGlobal());
    }

    internal void NoteCanonStructArray(ArrayType at)
    {
        if (_canonStructArrays.Contains(at)) return;
        if (InJob) { Later(() => NoteCanonStructArray(at)); return; } // (at the join)
        _canonStructArrays.Add(at);
        Constructed(at); Reflectable(at);
    }

    /// <summary>Every template array: the array of __Canon (a reference's size), and the arrays of shared generic structs.</summary>
    IEnumerable<(ArrayType At, int Size)> CanonArrayTemplates()
    {
        if (_canonArrayType is ArrayType ca && _typeIds.ContainsKey(ca)) yield return (ca, 4);
        // (the universal array: its element size is the descriptor's, Lower/UniversalArrays.cs)
        if (_univArrayType is ArrayType ua && _typeIds.ContainsKey(ua)) yield return (ua, 0);
        foreach (var at in _canonStructArrays) if (_typeIds.ContainsKey(at)) yield return (at, SizeOfAny(at.ElementType));
        var md = new List<ArrayType>();
        MdTemplatesHook(md);
        foreach (var at in md) yield return (at, 4);
    }

    // ---- hooks (Lower/CanonicalArrays.cs implements them; without it nothing changes)

    /// <summary>The made-type machinery is on for an array creator over an unfollowed element too (C: MadeArraysWanted).</summary>
    partial void MadeArraysWantedHook(ref bool wanted);
    bool MadeArraysWanted() { bool w = false; MadeArraysWantedHook(ref w); return w; }
    /// <summary>rt.exact_tid's made-array cases (C: every template array, md templates included); sets emitted, else the SZ cases above are emitted here.</summary>
    partial void EmitMadeArrayExactTidHook(LowBuilder e, int tid, System.Func<TypeDesc, int> final, ref bool emitted);
    /// <summary>The md-array templates (__Canon[,], ...), whose objects the cast tests send to DynTypes.IsInstance (C: MdTemplates).</summary>
    partial void MdTemplatesHook(List<ArrayType> into);
    LowFunction? _arrayStore;

    /// <summary>Wraps Rt.StoreCheck: a store into a made array is checked against its exact element type.</summary>
    void EmitCanonStoreCheck(System.Func<TypeDesc, int> final)
    {
        if (_canonArrayType == null || !_typeIds.ContainsKey(_canonArrayType) || _arrayStore == null) return;
        var m = CoreMethod("Il2Native.Runtime", "Rt", "StoreCheck");
        if (!_functions.TryGetValue(m, out var f)) return;
        var inner = Module.AddFunction("rt.store_check_canon", f.Sig);
        f.MoveBodyTo(inner);
        var e = new LowBuilder(f);
        e.Get(1); e.If();
        e.Get(0); e.Load(LOp.I32Load, 4); e.I32(final(_canonArrayType)); e.Op(LOp.I32Eq); e.If();
        e.Get(0); e.Get(1); e.Call(_arrayStore); e.Return();
        e.End(); e.End();
        e.Get(0); e.Get(1); e.Call(inner);
    }
}
