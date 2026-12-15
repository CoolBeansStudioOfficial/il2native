#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>Per-key TypeSets: the exact constructed types a value, a parameter, a method's
/// result, an instance field, a static, an array element or a ref slot can hold, as a flow-insensitive,
/// context-insensitive least fixed point over the bodies the reach phase holds. A set past <see cref="Cap"/> types, or
/// one the solve cannot see all the sources of, is Top: unknown, read as today's cone of the static type. Every set only
/// grows, so the result does not depend on the order methods are visited in.
/// <para>Open (Top) by rule, because stores the IR does not show may write them:</para>
/// <list type="bullet">
/// <item>the parameters of a method something outside the IR can call: a root of the reach phase (the entry, the
/// exports, the methods the generated code calls, seeded from the round before), a method whose address is taken
/// (ldftn, ldvirtftn: delegates, function pointers), a finalizer;</item>
/// <item>the result of a call to a method outside the solution, of an intrinsic other than the few it knows, of calli;</item>
/// <item>the fields of delegate types (lowering writes them at a delegate's construction);</item>
/// <item>every ref slot when the program stores a reference through a raw pointer, and every key the slot keys alias
/// (a ref T aliases the fields, statics and elements of a type T may be; Unsafe.As makes every reference type alias).</item>
/// </list>
/// <para>Reads see the keys a write may have reached (an element key: every element and slot key of a type that may
/// alias; a field or static: the slot keys) and keep the types the read's static type admits (static types are
/// truthful, as the cones assume). Solved on every solve: a lowering that imports a method late with references in it
/// (its stores unseen) fails the compile (Solver.Late, CheckEncodable).</para></summary>
public sealed partial class ProgramSolution
{
    public const int Cap = TypeSet.Cap;
    // IL2NATIVE_TYPESETS_CAP=n (a diagnosis, not sound for the later passes that assume the cap): the type sets' cap.
    static readonly int s_cap = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_CAP"), out int capEnv) ? capEnv : Cap;
    static readonly bool s_typeSetsTrace = Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_TRACE") == "1";

    /// <summary>The type sets were solved for this round (from round 1 on).</summary>
    public bool TypeSetsSolved { get; private set; }
    internal (long Ms, int Methods, int Evaluations, int Vars, int TopVars) TypeSetsTime;

    // a set: null is Top (unknown); otherwise the constructed type indices (into _all), sorted. A method's results
    // by Node.Id (no body is kept alive by them): the values' sets (Has: the value has one) and the virtual calls'
    // targets over their receivers' sets
    sealed class MethodTypes
    {
        public int[] Dense = [];
        public IdSet?[] Types = [];
        public bool[] Has = [];
        public Dictionary<int, MethodDesc[]>? Targets;
    }
    Dictionary<MethodDesc, MethodTypes> _methodTypes = new();

    /// <summary>The exact types a value of a method's body can have (constructed types, in stable order), or null when
    /// not known (Top, or the sets were not solved): then the value's static type's cone is all one can say.</summary>
    public IEnumerable<TypeDesc>? ExactTypes<T>(MethodDesc m, T n) where T : IIrNode<T> => ExactTypesById(m, n.Id);

    /// <summary>The types a memory key holds (a field, a static, an array's elements, a Slot: what a reference the solve
    /// cannot place reads), or null when not known (or not solved); empty when nothing is stored there.</summary>
    public IEnumerable<TypeDesc>? KeyTypes(MemKey k)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (!st.Ids.TryGetValue(new Var(VarKind.Key, null, 0, k), out int id)) return [];
        return st.Sets[id] is { } set ? Real(set).Items.ToArray().Select(i => _all![i]) : null;
    }

    /// <summary>The constructed types a load of a field (or a static) can give once the type sets are solved, as ReadKey
    /// joins them: the field key's set and those of the slot-like keys it may alias. Null: not solved, or unknown (Top).</summary>
    public IEnumerable<TypeDesc>? FieldHolds(FieldDesc f) => Holds(FKey(f));

    /// <summary>The same for an array's elements (the key Elem of the element type).</summary>
    public IEnumerable<TypeDesc>? ElementsHold(TypeDesc elementType) => Holds(MemKey.Elem(elementType));

    /// <summary>What the elements of an array object whose exact type is e[] can be: its own key, and the views of it as an array of
    /// a wider element type (an object[] store into a string[]), kept to what e admits; not the elements of arrays of
    /// narrower types that a read of the wider type may also see (ElementsHold).</summary>
    /// <summary>A key that may alias the elements of an array whose exact element type is e matters for them: the element or
    /// ref-slot key of a wider type (a view of the array as one of those), or a reinterpretation; any other kind of key does.</summary>
    bool ViewOfExactElements(TypeDesc e, MemKey own, MemKey k)
    {
        if (k.Kind is not (KeyKind.Elem or KeyKind.Slot)) return true;
        // (an element key's type is the static element type of an array reference, and one that can point at an e[] is a u[] that
        // e[] is assignable to: e casts to u (CanCastTo: base classes, interfaces, variance). A Slot's type is the value type of a
        // store whose array is not typed as one, or the pointee type of a reference the solve cannot place (`ref Hidden` made from
        // a pointer into an object[]): a Slot(V) with V narrower than e may still write e[]'s elements, so either direction. Today
        // ReinterpretAliases below keeps every Slot whenever the program has a reinterpretation, which the corelib always gives;
        // this keeps it without leaning on that)
        if (e.CanCastTo((TypeDesc)k.Target!)) return true;
        if (k.Kind == KeyKind.Slot && ((TypeDesc)k.Target!).CanCastTo(e)) return true;
        return ReinterpretAliases(own, k);
    }

    /// <summary>A read of the elements of arrays whose exact element type is e (the type sets' value of an element read of such
    /// an array), registering the reading method: ReadKey without the aliases that are other arrays' elements.</summary>
    IdSet? ReadElemsExact(State st, TypeDesc e, MethodDesc reader)
    {
        var own = MemKey.Elem(e);
        if (t_fx is { } fx)
        {
            int h = Handle(st, fx, new Var(VarKind.Key, null, 0, own));
            Reg(st, fx, h); NoteRead(h); RegKey(st, fx, h);
            IdSet? a0 = SetOfH(st, fx, h);
            foreach (int a in AliasesA(st, h, own))
            {
                if (a0 == null) break;
                if (!ViewOfExactElements(e, own, st.Vars[a].Key)) continue;
                a0 = Join(a0, st.Sets[a]);
            }
            return Filter(a0, e);
        }
        int id = VarId(st, new Var(VarKind.Key, null, 0, own));
        st.Readers[id].Add(ReaderState(reader));
        NoteRead(id);
        if (st.ReadKeys.Add(id)) st.ReadKeyList.Add(id);
        IdSet? acc = st.Sets[id];
        if (s_topRoots && acc == null) _readTops.Add(VarCause(st, id));
        foreach (int a in AliasesOf(st, id))
        {
            if (acc == null) break;
            if (!ViewOfExactElements(e, own, st.Vars[a].Key)) continue;
            acc = Join(acc, st.Sets[a]);
            if (s_topRoots && acc == null) _readTops.Add(st.Sets[a] == null ? VarCause(st, a) : ReadCapCause(st, id, a, reader));
        }
        return Filter(acc, e);
    }

    /// <summary>an element read through a receiver whose set is known and holds only single-dimensional arrays of a
    /// reference element type reads, for each such array type e[], what the elements of an array whose exact type is e[] can
    /// be (ReadElemsExact): not the covariant join of the static key with the elements of every narrower array type, which
    /// an object of exact type e[] never holds. Any other receiver set (unknown, empty, a non-array, a value-type element)
    /// reads the key as before (ReadKey).
    /// Sound because ReadElemsExact keeps every key an exact e[]'s elements are written through:
    /// - the wider views by the type system's own cast test (e.CanCastTo, ViewOfExactElements): array covariance over base
    ///   classes and interfaces (string[] as IComparable[] or object[]) and variance in the element (IEnumerable&lt;string&gt;[]
    ///   as IEnumerable&lt;object&gt;[]);
    /// - stelem and stelem.ref through any such view (an Elem key of a type e casts to);
    /// - ldelema then a store through the ref (ref locals, `ref a[i]`), Span&lt;T&gt;/Memory&lt;T&gt; and MemoryMarshal over the array,
    ///   IList&lt;T&gt;.set_Item through SZArrayHelper and CopyTo: their stores are Slot or Elem keys of a type e casts to
    ///   (a Slot key in either cast direction: ViewOfExactElements);
    /// - Array.Copy, Array.SetValue: the array model writes the element key of each array type the target can be, or
    ///   Elem(object) when its set is unknown (ModelSetBoxed, the copy model), both kept; Unsafe.As and other reinterpretations:
    ///   ReinterpretAliases; raw stores: RawRefStore and the escaped keys make the read the key's (ReadElemsExact joins
    ///   every alias that is not an Elem or Slot key).
    /// Pseudo-type ids (hook E) are mapped by Real first: they are delegates, so such a set reads the key.</summary>
    IdSet? ReadElemsOf(State st, MemKey k, IdSet? receivers, TypeDesc? staticType, MethodDesc reader)
    {
        if (Real(receivers) is not { } rs || rs.Count == 0) return ReadKey(st, k, staticType, reader);
        // (outside the token solve, a set mapped by Real holds constructed types only: an id past them is a site token read in
        // the wrong mode, the c553 class TargetsOver guards too)
        if (!_tokMode && rs.Items[^1] >= _all!.Length)
            throw new InvalidOperationException($"type sets: an element read in {reader} saw id {rs.Items[^1]} past the {_all.Length} constructed types outside the token solve");
        // (the element types a receiver set's arrays have, in the set's order, once per set and solve: the scan was a fifth of f449's
        // compile, with List.Contains over thousands of arrays. null: a receiver that is no such array, which reads the key.)
        if (!_elemsOfSet.TryGet(rs, out var elems))
        {
            List<TypeDesc>? found = new(2);
            HashSet<TypeDesc>? seen = rs.Count > 8 ? new() : null;
            foreach (int i in rs.Items)
            {
                if (TypeOfId(i) is not ArrayType { IsSzArray: true } a || a.ElementType.IsValueType || a.ElementType.IsPointer || a.ElementType.IsByRef || a.ElementType.IsFunctionPointer)
                { found = null; break; }
                if (seen != null ? seen.Add(a.ElementType) : !found.Contains(a.ElementType)) found.Add(a.ElementType);
            }
            elems = found?.ToArray();
            _elemsOfSet.Put(rs, elems);
        }
        if (elems == null) return ReadKey(st, k, staticType, reader);
        IdSet? acc = IdSet.Empty;
        foreach (var e in elems)
        {
            acc = Join(acc, ReadElemsExact(st, e, reader));
            if (acc == null) break;
        }
        return staticType != null ? Filter(acc, staticType) : acc;
    }

    public IEnumerable<TypeDesc>? ElementsHoldExact(TypeDesc e) => ElementsHoldExactSet(e) is { } set ? set.Items.ToArray().Select(i => _all![i]) : null;

    IdSet? ElementsHoldExactSet(TypeDesc e)
    {
        if (e.IsValueType || e.IsPointer || e.IsByRef) return HoldsSet(MemKey.Elem(e));
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (IsFrozen(st)) return FrozenRead(_frozenExact, MemKey.Elem(e), () => FrozenExactElements(st, e));
        var own = MemKey.Elem(e);
        int id = VarId(st, new Var(VarKind.Key, null, 0, own));
        IdSet? acc = st.Sets[id];
        foreach (int a in AliasesOf(st, id))
        {
            if (acc == null) break;
            var k = st.Vars[a].Key;
            if (!ViewOfExactElements(e, own, k)) continue;
            acc = Join(acc, k.Kind is KeyKind.Elem or KeyKind.Slot ? Filter(st.Sets[a], e) : st.Sets[a]);
        }
        return Real(acc);
    }

    IEnumerable<TypeDesc>? Holds(MemKey k) => HoldsSet(k) is { } set ? set.Items.ToArray().Select(i => _all![i]) : null;

    /// <summary>What a key holds, as the solve's ids (types, or in the site-token solve tokens); null: unknown or not solved.</summary>
    IdSet? HoldsSet(MemKey k)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (IsFrozen(st)) return FrozenRead(_frozenHolds, k, () => FrozenHolds(st, k));
        // (a key no operation named: a fresh one, as a reader would make it, empty but for the slots it may alias)
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        IdSet? acc = st.Sets[id];
        foreach (int s in AliasesOf(st, id))
        {
            if (acc == null) break;
            acc = Join(acc, st.Sets[s]);
        }
        return Real(acc);
    }

    /// <summary>A virtual call's targets over its receiver's types (null: not solved; use the slot's).</summary>
    public IReadOnlyList<MethodDesc>? CallTargetsOf(MethodDesc m, int nodeId) =>
        TypeSetsSolved && _methodTypes.TryGetValue(m, out var mt) && mt.Targets != null && mt.Targets.TryGetValue(nodeId, out var t) ? t : null;

    // ------------------------------------------------------------------ the solve

    /// <summary>The solve's variables: a parameter's or a result's types, a key's types, and for references (byrefs) a
    /// parameter's or a result's address set: the keys (dense ids) it may point at.</summary>
    enum VarKind : byte { Param, Ret, Key, AddrParam, AddrRet, Site }
    readonly record struct Var(VarKind Kind, MethodDesc? Method, int Index, MemKey Key);

    sealed class State
    {
        public readonly Dictionary<Var, int> Ids = new();
        public readonly List<Var> Vars = [];
        public readonly List<IdSet?> Sets = [];
        /// <summary>The variables whose unknown set (null) is LeafTop (Memory/LeafTop.cs). // leaf-top: the kind's bit</summary>
        public readonly HashSet<int> LeafTop = [];
        public readonly List<HashSet<MethodState>> Readers = [];
        /// <summary>The slot-like keys (Slot, Elem) written so far, and the read keys registered, for aliasing.</summary>
        public readonly List<int> SlotLike = [];
        public readonly HashSet<int> ReadKeys = [];
        public readonly List<int> ReadKeyList = [];
        /// <summary>The field and static keys whose address reached what the solve cannot follow (EscapeKeys): only they
        /// share their memory with the Slot keys.</summary>
        public readonly HashSet<int> Escaped = [];
        public bool RawRefStore;
        /// <summary>The key variables a store of a reference through an address wrote (WriteThrough: a key the address
        /// names, or the Slot or Elem key of its type when the address is not known): Groups.cs reads them, a key so written
        /// has stores no direct field or element store shows. Its readers that need every store seen read this one
        /// (Groups.DelegateFieldTargets: "every write to the field is a store I indexed").</summary>
        public readonly HashSet<int> WrittenThrough = [];
        /// <summary>WrittenThrough without the stores through a parameter address sites place: those are their
        /// callers' stores, which Groups closes or links at the store through the callers' hubs. Its readers are the hub
        /// closings (Groups.ScanBodies' "a store through an address", LeafWrittenThrough).</summary>
        public readonly HashSet<int> UnplacedWrittenThrough = [];
        /// <summary>Each store through an address ClassifyAddress calls Unknown, by its address node, with the address set of
        /// its last evaluation (sets only grow, so the last one holds every earlier one). Its keys are written as always but not
        /// unplaced; SettleSolvedPlacement adds them to UnplacedWrittenThrough after the solve when the set doesn't qualify.</summary>
        public readonly Dictionary<(MethodDesc, int), IdSet> SolvedThrough = new();
        public bool SolvedSettled;
    }

    State? _ts;
    HashSet<MethodDesc>? _externalParams;

    // IL2NATIVE_TYPESETS_TOPROOTS=1 (a diagnosis): why each variable is unknown (Top). Each Top variable gets a cause: its own (an
    // initialisation that says unknown: an external parameter, a delegate's field, a raw slot; or a value no rule gives a set to) or
    // the causes of the Top values it was written from (a propagation). The roots are the causes with none behind them; the report
    // ranks them by the variables they reach. Off: no cost beyond a flag test.
    static readonly bool s_topRoots = Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_TOPROOTS") == "1";
    sealed class Cause { public string Kind = "", Desc = ""; public List<Cause>? From; public int Id; public int[]? Roots; }
    readonly Dictionary<int, Cause> _varTop = new();
    readonly Dictionary<(MethodDesc, int), Cause> _nodeTop = new();
    readonly List<Cause> _readTops = new();
    int _causeIds;
    Cause NewCause(string kind, string desc, List<Cause>? from = null) => new() { Kind = kind, Desc = desc, From = from is { Count: > 0 } ? from : null, Id = _causeIds++ };
    // (a read whose join with a known alias went over the cap: the read's own root, not the alias's)
    readonly Dictionary<(int, int), Cause> _readCaps = new();
    Cause ReadCapCause(State st, int id, int alias, MethodDesc reader) => _readCaps.TryGetValue((id, alias), out var c) ? c : _readCaps[(id, alias)] = NewCause("read-cap", $"{st.Vars[id]} read with its alias {st.Vars[alias]} over the cap in {reader}");
    Cause VarCause(State st, int id) => _varTop.TryGetValue(id, out var c) ? c : _varTop[id] = NewCause("unknown", st.Vars[id].ToString());
    List<Cause> OperandCauses(FNode n)
    {
        var l = new List<Cause>();
        if (n.IsNull) return l;
        int from = n.Op is Opc.StFld or Opc.StElem or Opc.StInd && n.ArgCount > 1 ? n.ArgCount - 1 : 0;
        for (int i = from; i < n.ArgCount; i++) if (n.A[i].Kind == VK.Ref && _nodeTop.TryGetValue((_curMethod!, n.A[i].Id), out var c)) l.Add(c);
        return l;
    }

    // The delegates (tracked as NativeAOT tracks ldftn targets): per exact delegate type, the methods its creation sites
    // name. A delegate's Invoke returns what those methods return (Value, below), over the receiver's exact types. A type with a
    // creation the sites do not show (a newobj of a pointer that is no ldftn or ldvirtftn), or any delegate made by reflection
    // (CreateDelegate, a function pointer's delegate, the object-array thunks), is unknown: its Invoke's result is Top, as before.
    readonly Dictionary<TypeDesc, List<MethodDesc>> _dlgMethods = new();
    readonly HashSet<TypeDesc> _dlgUnknown = new();
    bool _dlgDynamic;

    /// <summary>The types a delegate of this exact type can hold as its target (the groups' per-type hub): what its creation
    /// sites pass (their exact types, from the solved sets), or null when unknown: a type made some other way, a delegate
    /// made by reflection, an unsolved round, a site whose target's set is Top. (WithList, MemberwiseClone: the same
    /// type's targets.)</summary>
    /// <summary>The delegate model is on for the groups (the sets solved, no delegate made by reflection or the object-array thunks).</summary>
    internal bool DelegateModelOn => TypeSetsSolved && !_dlgDynamic;

    /// <summary>The delegate sites by delegate type (DelegateTargetSet's), made once: in the freeze stage (FreezeReads) before the lowering
    /// jobs ask, not by the first job that asks (two jobs filled one table at once).</summary>
    Dictionary<TypeDesc, List<(MethodDesc Caller, int TargetNode, TypeDesc? TargetType)>> DelegateSites()
    {
        if (_dlgSites is { } made) return made;
        var sites = new Dictionary<TypeDesc, List<(MethodDesc Caller, int TargetNode, TypeDesc? TargetType)>>();
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
                foreach (var dl in su.Delegates)
                {
                    if (!sites.TryGetValue(dl.Delegate, out var l)) sites[dl.Delegate] = l = [];
                    l.Add((m, dl.TargetNode, dl.TargetType));
                }
        EnsureIndex();
        _allIndex ??= _all!.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        return _dlgSites = sites;
    }

    internal IdSet? DelegateTargetSet(TypeDesc d)
    {
        if (!TypeSetsSolved || _dlgDynamic || _dlgUnknown.Contains(d) || !_dlgMethods.ContainsKey(d)) return null;
        if (_dlgTargets.TryGet(d, out var known)) return known;
        var dlgSites = DelegateSites();
        var ids = new List<int>();
        IdSet? r = null;
        bool ok = dlgSites.TryGetValue(d, out var sites);
        if (ok)
            foreach (var (caller, node, ttype) in sites!)
            {
                if (ttype == null) continue;
                if (ExactTypesById(caller, node) is not { } ex) { ok = false; break; }
                foreach (var t in ex) if (_allIndex!.TryGetValue(t, out int i)) ids.Add(i);
            }
        if (ok) r = Pool.Of(ids);
        return _dlgTargets.Put(d, r);
    }
    Dictionary<TypeDesc, List<(MethodDesc Caller, int TargetNode, TypeDesc? TargetType)>>? _dlgSites;
    readonly Dictionary<TypeDesc, IdSet?> _dlgTargets = new();
    /// <summary>Every root of the reach phase (the entry, the exports, what generated code calls), whether or not the IR
    /// calls it too: Groups.cs counts only the IR's calls as a method's callers when it is none.</summary>
    internal HashSet<MethodDesc>? ExternalRoots;

    /// <summary>Solves the type sets over the held bodies (Solver.Solve, before the released types are taken).</summary>
    internal void SolveTypeSets(IReadOnlyCollection<MethodDesc> externalRoots)
    {
        // (the constructed types' index, which the released types and the cones need anyway: not timed as the solve's)
        EnsureIndex();
        SolveTypeSetsOnce(externalRoots);
    }

    /// <summary>The calling thread's CPU time (100 ns ticks; 0 off Windows), for the trace: wall time on a loaded
    /// machine says little.</summary>
    static long ThreadCpuTicks()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        return GetThreadTimes(GetCurrentThread(), out _, out _, out long k, out long u) ? k + u : 0;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void SolveTypeSetsOnce(IReadOnlyCollection<MethodDesc> externalRoots)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long cpu0 = s_typeSetsTrace ? ThreadCpuTicks() : 0;
        _elemsOfSet.Clear();
        EnsureIndex();
        long idxMs = clock.ElapsedMilliseconds;
        var st = _ts = new State();
        PseudoBegin();
        var bodies = new Dictionary<MethodDesc, FBody>();
        foreach (var m in Methods.Items) if (FlatBody(m) is { } b) bodies[m] = b;
        long bodiesMs = clock.ElapsedMilliseconds;
        // the methods something outside the IR may call
        // (a root no IR edge reaches: the entry, an export, a seed only generated code calls. A seed the IR reaches too
        // is called by generated code only if it is one of the kinds below: lowering's own calls are to Il2Native.Runtime's
        // methods, finalizers, constructors (an allocation's this: seeded exact for every constructor below), attribute
        // constructors (from the metadata's thunks), Type.FromId (an int) and argument-less throw helpers)
        // (only the roots' membership is asked: the slot calls' targets are worked out only when a root is virtual, the
        // static constructors only when a root is one)
        var roots = externalRoots.ToHashSet();
        ExternalRoots = roots;
        bool virtualRoot = roots.Any(r => r.IsVirtual), cctorRoot = roots.Any(r => r.IsStaticConstructor);
        var irCallees = new HashSet<MethodDesc>();
        // (each slot and receiver type once: many call sites share them)
        var slotCalls = virtualRoot ? new HashSet<(MethodDesc, TypeDesc?)>() : null;
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
            {
                foreach (var c in su.Calls) if (roots.Contains(c)) irCallees.Add(c);
                if (slotCalls != null) foreach (var (slot, recv, _) in su.SlotCalls) slotCalls.Add((slot, recv));
                if (cctorRoot) foreach (var t in su.Initializes) if (t.GetStaticConstructor() is { } cc && roots.Contains(cc)) irCallees.Add(cc);
            }
        if (slotCalls != null) { WarmTargets([.. slotCalls]); foreach (var (slot, recv) in slotCalls) foreach (var c in Targets(slot, recv)) if (roots.Contains(c)) irCallees.Add(c); }
        var ext = _externalParams = [.. externalRoots.Where(r => !irCallees.Contains(r))];
        long irMs = clock.ElapsedMilliseconds;
        foreach (var m in Methods.Items)
            if (m.OwningType is MetadataType ot && (ot.GetNamespace() == "Il2Native.Runtime" || m.IsConstructor && DerivesFrom(ot, "System", "Attribute"))) ext.Add(m);
        foreach (var x in _all!) if (FinalizerOf(x) is { } fin) ext.Add(fin);
        _dlgMethods.Clear(); _dlgUnknown.Clear();
        _dlgDynamic = Methods.Items.Any(dm0 => dm0.OwningType is MetadataType dt0 && (dm0.GetName() is "CreateDelegate" or "CreateDelegateInternal" or "GetDelegateForFunctionPointer" or "CreateObjectArrayDelegate" or "ObjectArrayDelegate" && dt0.GetNamespace() is "System" or "System.Reflection" or "System.Runtime.InteropServices" or "Internal.Runtime.Augments" or "Il2Native.Runtime"));
        foreach (var b in bodies.Values)
            foreach (var bl in b.Blocks)
                foreach (var n in bl.Code)
                {
                    if (n.Op == Opc.NewObj && n.X is MethodDesc dctor && dctor.OwningType.IsDelegate)
                    {
                        var dtype = dctor.OwningType;
                        if (dctor.Signature.Length == 2 && n.ArgCount == 2 && n.A[1].Op == Opc.LdFtn && n.A[1].X is MethodDesc dmeth)
                        {
                            if (!_dlgMethods.TryGetValue(dtype, out var dl)) _dlgMethods[dtype] = dl = [];
                            if (!dl.Contains(dmeth)) dl.Add(dmeth);
                        }
                        // (a virtual method's delegate, newobj D(x, ldvirtftn m): it runs m's implementation on x's exact type, which
                        // Targets(m) holds, since it is m's implementations over every constructed type of m's owner's cone and x is one
                        // of those. So D's methods take all of them, as the ldvirtftn's external roots below do.)
                        else if (dctor.Signature.Length == 2 && n.ArgCount == 2 && n.A[1].Op == Opc.LdVirtFtn && n.A[1].X is MethodDesc dvm)
                        {
                            if (!_dlgMethods.TryGetValue(dtype, out var dl)) _dlgMethods[dtype] = dl = [];
                            foreach (var dt in Targets(dvm)) if (!dl.Contains(dt)) dl.Add(dt);
                        }
                        else _dlgUnknown.Add(dtype);
                    }
                    if (n.Op == Opc.LdFtn && n.X is MethodDesc fm) { ext.Add(fm); if (s_typeSetsTrace && Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_SHOW") is { } sh && fm.ToString()!.Contains(sh)) Console.Error.WriteLine("typesets: ldftn " + fm + " in " + b.Method); }
                    else if (n.Op == Opc.LdVirtFtn && n.X is MethodDesc vm) { ext.Add(vm); foreach (var t in Targets(vm)) ext.Add(t); }
                    else if (n.Op == Opc.StInd && n.ArgCount > 1 && n.A[1].Kind == VK.Ref && AddressKeyOf(n.A[0]) == null && n.A[0].Type is not ByRefType) st.RawRefStore = true;
                }
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: delegates: {_dlgMethods.Count} types with creation sites ({_dlgMethods.Values.Sum(x => x.Count)} methods), {_dlgUnknown.Count} unknown types, dynamic {_dlgDynamic}" + (_dlgDynamic ? ": " + string.Join(", ", Methods.Items.Where(x => x.GetName() is "CreateDelegate" or "CreateDelegateInternal" or "GetDelegateForFunctionPointer" or "CreateObjectArrayDelegate" or "ObjectArrayDelegate").Take(6)) : ""));
        // (each body's state made on every core before the first evaluation (MethodState.Of reads the body and its summary alone), taken
        // by its first evaluation)
        {
            var list = new List<(MethodDesc M, FBody B)>(bodies.Count);
            foreach (var (bm, bb) in bodies) if (!_methodStates.ContainsKey(bm)) list.Add((bm, bb));
            var made = new MethodState[list.Count];
            Il2Native.IL.Ir.Work.Each(list.Count, k => made[k] = MethodState.Of(list[k].M, list[k].B, Summary(list[k].M)), per: 16);
            _prebuilt.Clear();
            for (int k = 0; k < list.Count; k++) _prebuilt[list[k].M] = made[k];
        }
        var work = new Queue<MethodDesc>();
        var queued = new HashSet<MethodDesc>();
        void Enqueue(MethodDesc m) { if (bodies.ContainsKey(m) && queued.Add(m)) work.Enqueue(m); }
        int evaluations = 0;
        long setupMs = clock.ElapsedMilliseconds, firstTicks = 0, laterTicks = 0;
        // (the type solve in rounds on every core (TypeSetsRounds.cs); the site-token solve and the diagnoses that follow one write as it
        // is made, one method after the other)
        if (!_tokMode && !s_topRoots && s_whyTop == null) evaluations = SolveRounds(st, bodies);
        else
        {
            _enqueueNow = Enqueue;
            foreach (var m in Methods.Items) Enqueue(m);
        }
        while (work.Count > 0)
        {
            var m = work.Dequeue();
            queued.Remove(m);
            evaluations++;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool firstEval = !_methodStates.ContainsKey(m);
            Evaluate(m, bodies[m], st, Enqueue);
            if (firstEval) firstTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; else laterTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        _enqueueNow = null;
        _prebuilt.Clear();
        foreach (var (m, ms) in _methodStates) _methodTypes[m] = new MethodTypes { Dense = ms.Dense, Types = RealAll(ms.Local), Has = ms.Has, Targets = ms.Targets };
        _methodStates.Clear();
        static long Ms(long t) => t * 1000 / System.Diagnostics.Stopwatch.Frequency;
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: evaluate: build {Ms(_tBuild)}, loop {Ms(_tLoop - _tBuild)} ({_nVisits} visits, {_nValue} values, {_nTargets} targets), sinks {Ms(_tSinks)} ({_nSinks}) ms, ids {_nIds}");
        if (s_typeSetsTrace && TypeSetsRounds.Rounds > 0) Console.Error.WriteLine($"typesets: rounds {TypeSetsRounds.Rounds}, evaluated again on the compile thread {TypeSetsRounds.Fallbacks}, prepare {Ms(TypeSetsRounds.Prepare)} ms, evaluations on the pool {Ms(TypeSetsRounds.A)} ms, applied {Ms(TypeSetsRounds.B)} ms");
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: phases: setup {setupMs} ms (index {idxMs}, bodies {bodiesMs}, callees {irMs}), first evaluations {firstTicks * 1000 / System.Diagnostics.Stopwatch.Frequency} ms, later {laterTicks * 1000 / System.Diagnostics.Stopwatch.Frequency} ms");
        TypeSetsSolved = true;
        TypeSetsTime = (clock.ElapsedMilliseconds, bodies.Count, evaluations, st.Vars.Count, st.Sets.Count(x => x == null));
        if (s_typeSetsTrace)
        {
            var byKind = st.Vars.Select((v, i) => (v, i)).GroupBy(x => x.v.Kind == VarKind.Key ? "Key " + x.v.Key.Kind : x.v.Kind.ToString())
                .Select(g => $"{g.Key} {g.Count(x => st.Sets[x.i] == null)}/{g.Count()}");
            Console.Error.WriteLine("typesets: unknown by kind: " + string.Join(", ", byKind) + "; external methods " + ext.Count);
            Console.Error.WriteLine($"typesets: holder keys: {_splitField.Count(x => x.Value)} split fields of {_splitField.Count} asked, {st.Vars.Count(v => v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Field && v.Key.Index != 0)} holder key variables ({st.Vars.Select((v, i) => (v, i)).Count(x => x.v.Kind == VarKind.Key && x.v.Key.Kind == KeyKind.Field && x.v.Key.Index != 0 && st.Sets[x.i] == null)} unknown), {_paramStores.Count(x => x.Value.Length > 0)} methods with parameter stores ({_paramStores.Sum(x => x.Value.Length)} stores)");
            if (Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_SHOW") is { Length: > 0 } show)
                for (int i = 0; i < st.Vars.Count; i++)
                {
                    var v = st.Vars[i];
                    string name = v.Kind == VarKind.Key ? v.Key.ToString() : v.Kind + " " + v.Method + (v.Kind == VarKind.Param ? " #" + v.Index : "");
                    if (!name.Contains(show, StringComparison.Ordinal)) continue;
                    Console.Error.WriteLine("typesets: " + name + " = " + (st.Sets[i] is { } x ? "{" + string.Join(", ", x.Items.ToArray().Select(t => _all![t].ToString())) + "}" : "unknown") + (v.Kind == VarKind.Param && ext.Contains(v.Method!) ? " (external)" : ""));
                }
        }
        if (s_topRoots) TopRootsReport(st);
        if (s_typeSetsTrace) Console.Error.WriteLine($"typesets: {bodies.Count} bodies, {evaluations} evaluations, {st.Vars.Count} variables ({TypeSetsTime.TopVars} unknown){(st.RawRefStore ? ", a reference stored through a raw pointer: every slot unknown" : "")}; {clock.ElapsedMilliseconds} ms, cpu {(ThreadCpuTicks() - cpu0) / 10000} ms");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] int VarId(State st, Var v)
    {
        if (st.Ids.TryGetValue(v, out int id)) return id;
        if (InRoundEval) throw new SerialOnly();
        id = st.Vars.Count;
        st.Ids[v] = id;
        st.Vars.Add(v);
        var init = InitOf(st, v);
        st.Sets.Add(init);
        if (v.Kind == VarKind.Key && v.Key.ToString() == "Elem T object") Console.Error.WriteLine("PROBE varid " + id + " init " + (init is { } pi ? string.Join(",", pi.Items.ToArray().Select(PseudoName)) : "top") + " tok " + _tokMode + " in " + _curMethod + " | " + string.Join(" / ", Environment.StackTrace.Split((char)10).Skip(2).Take(5).Select(x => x.Trim())));
        if (s_topRoots && init == null) _varTop[id] = NewCause("init", v.Kind + " " + (v.Method != null ? v.Method.ToString() : "") + (v.Kind == VarKind.Key ? v.Key.ToString() : "") + " " + (v.Kind == VarKind.Param ? (_externalParams!.Contains(v.Method!) ? "(external parameter)" : "") : v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Field && ((FieldDesc)v.Key.Target!).OwningType is MetadataType { } dft && IsDelegateBase(dft) ? "(a delegate field)" : v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Slot ? "(raw ref store)" : "(not covered)"));
        st.Readers.Add([]);
        if (v.Kind == VarKind.Key && v.Key.Kind is KeyKind.Slot or KeyKind.Elem)
        {
            st.SlotLike.Add(id);
            // (a slot-like key made with something in it (InitOf: a compile-time static constructor's data, a raw store's Top) is a
            // change of what the keys it may alias read: their readers run again, as for a write. Without it a read made before the
            // key was would miss its contents, and the result would depend on the order the methods ran in)
            if (init is not { IsEmpty: true })
            {
                if (_freshDefer != null) _freshDefer.Add(id);
                else if (_enqueueNow != null) Changed(st, v, id, _enqueueNow);
            }
        }
        return id;
    }

    /// <summary>A new variable's set before any write (VarId's rule, pure: the frozen reads use it for a key that is no variable).</summary>
    IdSet? InitOf(State st, Var v)
    {
        // (the parameters of an externally callable method, a delegate's fields, a raw store's slots: unknown)
        IdSet? init = IdSet.Empty;
        if (v.Kind is VarKind.Param or VarKind.AddrParam && _externalParams!.Contains(v.Method!)) init = ExternalParameter(v.Method!, v.Index);
        if (v.Kind == VarKind.AddrRet && !Covers(v.Method!)) init = null;
        // (a constructor's this: the object an allocation made, of exactly its type, whoever allocated it; a base
        // constructor's comes from its subclasses' constructors in the IR)
        else if (v.Kind == VarKind.Param && v.Index == 0 && v.Method!.IsConstructor && !v.Method.Signature.IsStatic) init = _tokMode && s_siteHeap > 0 ? IdSet.Empty : Exact(v.Method.OwningType) ?? IdSet.Empty;
        if (v.Kind == VarKind.Ret && !Covers(v.Method!)) init = null;
        if (v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Field && ((FieldDesc)v.Key.Target!).OwningType is MetadataType { } ot && IsDelegateBase(ot)) init = null;
        if (v.Kind == VarKind.Key && v.Key.Kind == KeyKind.Slot && st.RawRefStore) init = null;
        // (what the compile-time run of static constructors left there: data, no store in the IR)
        if (init != null && v.Kind == VarKind.Key && v.Key.Kind is KeyKind.Static or KeyKind.Field or KeyKind.Elem)
        {
            var pk = v.Key.Index != 0 ? v.Key with { Index = 0 } : v.Key;
            if (_host.PreinitHolds(pk) is not { } held) init = null;
            else foreach (var t in held) { if (Exact(t) is not { } x) { init = null; break; } init = Join(init, x); }
        }
        return init;
    }

    // ---- the frozen read view (the lowering jobs': FreezeReads in the freeze stage, ProgramSolution.FreezeForJobs). After FreezeReads, the reads of
    // what a key holds (HoldsSet, ElementsHoldExactSet, and FieldHolds, ElementsHold, ElementsHoldExact, Holds through them) make no
    // variable, no alias list and no slot-like key: an existing variable is looked up, a key that is none gets InitOf, and the slot-like
    // keys that may alias it are those of the frozen state. Each answer is memoised per key; outside the jobs the first computation of a
    // key is under a lock, in a job it is not (the lazy caches it reaches are filled in the job's own layer, JobLayer); every later read
    // is lock-free. A new solve (a new State) ends the freeze.
    State? _frozenState;
    readonly object _frozenLock = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<MemKey, IdSet?> _frozenHolds = new(), _frozenExact = new();

    /// <summary>Freezes the read side of the solved type sets (after the round's last solve, before lowering reads them from several
    /// threads): every alias list made so far is brought up to date once; from now on the reads write nothing the solve keeps.</summary>
    public void FreezeReads()
    {
        if (!TypeSetsSolved || _ts is not { } st || _tokMode) return;
        foreach (int id in _aliasesOf.Keys.ToArray()) AliasesOf(st, id);
        foreach (int id in _aliasesOfWrite.Keys.ToArray()) ReadersOfWrite(st, id);
        // (KeysMayAlias0's lazy answers, made now)
        _anyUnsafeAs ??= Methods.Items.Any(m => Summary(m) is { } su && su.Aliased.Count > 0);
        if (_anyUnsafeAs == true) Reinterpretations();
        _frozenHolds.Clear(); _frozenExact.Clear();
        _allIndex ??= BuildAllIndex(); // (Exact's index: made here, not by the first job that asks)
        // (the delegate sites and the holder counts: made here, not by the first job that asks)
        if (!_dlgDynamic) DelegateSites();
        _ = ReflectScope(); // (reflection's settable fields, which InitPatternField asks)
        HolderCounts();
        _frozenState = st;
        // (the site tokens' state too: a token query then reads it in place on its own thread, SiteTokens.cs TokRead)
        FreezeTokReads();
    }

    /// <summary>The number of the type-set solve's variables now (a check that a read made none).</summary>
    public int TypeSetVariables => _ts?.Vars.Count ?? 0;

    /// <summary>The reads are frozen on this state (and the site-token solve's store is not swapped in).</summary>
    bool IsFrozen(State st) => ReferenceEquals(_frozenState, st) && !_tokMode;

    IdSet? FrozenRead(System.Collections.Concurrent.ConcurrentDictionary<MemKey, IdSet?> memo, MemKey k, Func<IdSet?> compute)
    {
        if (memo.TryGetValue(k, out var r)) return r;
        // (in a lowering job the computation writes only the job's own layer (JobLayer): no lock, and an answer two jobs make at once is
        // the same set, a function of the frozen state)
        if (JobLayer.InJob) return memo.GetOrAdd(k, compute());
        lock (_frozenLock)
        {
            if (memo.TryGetValue(k, out r)) return r;
            r = compute();
            memo[k] = r;
            return r;
        }
    }

    /// <summary>The slot-like keys of the frozen state that may alias key k (its variable id, or -1 when it is none), other than itself.</summary>
    IEnumerable<int> FrozenAliases(State st, int id, MemKey k)
    {
        if (id >= 0 && AliasesOfNow.TryGetValue(id, out var al) && al.Seen == st.SlotLike.Count) return al.Ids;
        var l = new List<int>();
        foreach (int sk in st.SlotLike)
        {
            if (sk == id) continue;
            if (id >= 0 ? KeysMayAlias(st, id, sk) : FrozenMayAlias(st, k, sk)) l.Add(sk);
        }
        return l;
    }

    /// <summary>KeysMayAlias(st, rid, wid) for a read key that is no variable (so it never escaped).</summary>
    bool FrozenMayAlias(State st, MemKey r, int wid)
    {
        MemKey w = st.Vars[wid].Key;
        // (an escaped frame variable's key: KeysMayAlias(st, rid, wid)'s rule; its target is its method, no type to compare)
        if (w.Kind == KeyKind.Var) return r.Kind == KeyKind.Slot && r.Target is TypeDesc { IsValueType: false };
        if (r.Kind == KeyKind.Var) return false;
        if (w.Kind == KeyKind.Elem && r.Kind is KeyKind.Field or KeyKind.Static) return false;
        bool rf = r.Kind is KeyKind.Field or KeyKind.Static, wf = w.Kind is KeyKind.Field or KeyKind.Static;
        if (rf && wf) return false;
        if (rf && w.Kind == KeyKind.Slot) return false;
        if (wf && r.Kind == KeyKind.Elem) return false;
        // (an element key that is no variable never escaped either)
        if (r.Kind == KeyKind.Elem && w.Kind == KeyKind.Slot) return false;
        return KeysMayAlias(r, w);
    }

    /// <summary>HoldsSet on the frozen state.</summary>
    IdSet? FrozenHolds(State st, MemKey k)
    {
        var v = new Var(VarKind.Key, null, 0, k);
        int id = st.Ids.TryGetValue(v, out int x) ? x : -1;
        IdSet? acc = id >= 0 ? st.Sets[id] : InitOf(st, v);
        foreach (int s in FrozenAliases(st, id, k))
        {
            if (acc == null) break;
            acc = Join(acc, st.Sets[s]);
        }
        return Real(acc);
    }

    /// <summary>ElementsHoldExactSet on the frozen state.</summary>
    IdSet? FrozenExactElements(State st, TypeDesc e)
    {
        var own = MemKey.Elem(e);
        var v = new Var(VarKind.Key, null, 0, own);
        int id = st.Ids.TryGetValue(v, out int x) ? x : -1;
        IdSet? acc = id >= 0 ? st.Sets[id] : InitOf(st, v);
        foreach (int a in FrozenAliases(st, id, own))
        {
            if (acc == null) break;
            var k = st.Vars[a].Key;
            if (!ViewOfExactElements(e, own, k)) continue;
            acc = Join(acc, k.Kind is KeyKind.Elem or KeyKind.Slot ? Filter(st.Sets[a], e) : st.Sets[a]);
        }
        return Real(acc);
    }

    /// <summary>A key's alias list and how far into the candidate list (SlotLike or ReadKeyList) it is made.</summary>
    sealed class AliasList { public readonly List<int> Ids = []; public int Seen; public int Key = -1; }

    Dictionary<int, AliasList> _aliasesOf = new();

    /// <summary>The slot-like keys that may alias a read key (other than itself): each list is brought up to date with
    /// the keys that appeared since it was last asked for.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] List<int> AliasesOf(State st, int id)
    {
        if (InRoundEval) throw new SerialOnly();
        if (!_aliasesOf.TryGetValue(id, out var r)) _aliasesOf[id] = r = new AliasList { Key = id };
        for (; r.Seen < st.SlotLike.Count; r.Seen++)
        {
            int sk = st.SlotLike[r.Seen];
            if (sk != id && KeysMayAlias(st, id, sk)) r.Ids.Add(sk);
        }
        return r.Ids;
    }

    Dictionary<int, AliasList> _aliasesOfWrite = new();

    /// <summary>The read keys a write to slot-like key id may reach (other than itself), brought up to date the same way.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] List<int> ReadersOfWrite(State st, int id)
    {
        if (InRoundEval) throw new SerialOnly();
        if (!_aliasesOfWrite.TryGetValue(id, out var r)) _aliasesOfWrite[id] = r = new AliasList();
        for (; r.Seen < st.ReadKeyList.Count; r.Seen++)
        {
            int rk = st.ReadKeyList[r.Seen];
            if (rk != id && KeysMayAlias(st, rk, id)) r.Ids.Add(rk);
        }
        return r.Ids;
    }

    static bool IsDelegateBase(MetadataType t) => t.GetNamespace() == "System" && t.GetName() is "Delegate" or "MulticastDelegate";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? Join(IdSet? a, IdSet? b)
    {
        if (a is not { } x || b is not { } y) return null;
        var u = Pool.Join(x, y);
        if (CapCount(u) > (_tokMode ? s_tokCap : s_cap)) { _capped = true; return null; }
        return NormalizePseudo(u);
    }
    bool _capped;

    /// <summary>Grows a variable; its readers (and, for a slot-like key, the readers of the keys it aliases) run again.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Write(State st, Var v, IdSet? add, Action<MethodDesc> enqueue, FNode src = default)
    {
        if (t_fx is { } fx)
        {
            bool leafOk = LeafOk(add, src);
            // (a write the round's state holds already changes nothing when applied: the variable's set then holds the round's, and a
            // LeafTop variable keeps its bit for a leaf write. Kept only when it may change something, or makes the variable)
            if (st.Ids.TryGetValue(v, out int wid) && (st.Sets[wid] is { } cur ? add is { } a && a.IsSubsetOf(cur) : leafOk || !st.LeafTop.Contains(wid))) return;
            fx.Ops.Add(new FxOp(FxKind.Write, v, add, leafOk, 0));
            return;
        }
        WriteCore(st, v, add, enqueue, src, null);
    }

    /// <summary>Write, in place; leafOk: LeafOk(add, src) as the evaluation that made the write saw it (null: asked now).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void WriteCore(State st, Var v, IdSet? add, Action<MethodDesc> enqueue, FNode src, bool? leafOk)
    {
        if (_tokMode && s_siteHeap > 0 && !_inSiteStore && v.Kind == VarKind.Key && v.Key.Kind is KeyKind.Field or KeyKind.Elem && SiteKeyWorthy(v.Key)) WriteSite(st, v.Key, -1, add, enqueue);
        int id = VarId(st, v);
        var old = st.Sets[id];
        if (old == null)
        {
            // leaf-top: a LeafTop variable given a value that is not a leaf box becomes Top (src: the node moved, if any)
            if (st.LeafTop.Count > 0 && st.LeafTop.Contains(id) && !(leafOk ?? LeafOk(add, src))) { st.LeafTop.Remove(id); Changed(st, v, id, enqueue); }
            return;
        }
        if (s_topRoots) _capped = false;
        var nw = Join(old, add);
        if (nw is { } ns && old is { } os && ns.Equals(os)) return;
        // leaf-top: the fall to Top of leaves and LeafTop values is LeafTop
        if (nw == null && LeafTopOn && AllLeaf(old.Value) && (leafOk ?? LeafOk(add, src))) st.LeafTop.Add(id);
        if (nw == null && s_whyTop != null && v.Key.ToString() is { } kn && kn.Contains(s_whyTop)) Console.Error.WriteLine($"typesets: {v.Kind} {kn} became unknown in {_curMethod} at {CurOp} {CurX} ({(add == null ? "the value is unknown" : add.Value.Count + " types joined to " + ((IdSet)old).Count)})");
        if (s_topRoots && nw == null && !_varTop.ContainsKey(id))
        {
            var oc = OperandCauses(_curNode);
            bool capHit = _capped;
            _varTop[id] = oc.Count > 0 ? NewCause("propagation", st.Vars[id].ToString() + " from " + _curMethod, oc) : NewCause(capHit ? "write-cap" : "write", st.Vars[id].ToString() + " by " + CurOp + " " + CurX + " in " + _curMethod);
        }
        st.Sets[id] = nw;
        if (st.Vars[id].Kind == VarKind.Key && st.Vars[id].Key.ToString() == "Elem T object") Console.Error.WriteLine("PROBE write " + id + " = " + (nw is { } pw ? string.Join(",", pw.Items.ToArray().Select(PseudoName)) : "top") + " in " + _curMethod);
        Changed(st, v, id, enqueue);
    }

    /// <summary>A variable changed: its readers, and for a slot-like key the readers of the keys it aliases, run again.</summary>
    void Changed(State st, Var v, int id, Action<MethodDesc> enqueue)
    {
        Notify(st, id, enqueue);
        if (v.Kind == VarKind.Key && (v.Key.Kind is KeyKind.Slot or KeyKind.Elem || st.Escaped.Contains(id)))
            foreach (int rk in ReadersOfWrite(st, id)) Notify(st, rk, enqueue);
    }

    void TopRootsReport(State st)
    {
        var roots = new Dictionary<int, (Cause C, int Vars)>();
        int[] RootsOf(Cause c)
        {
            if (c.Roots != null) return c.Roots;
            if (c.From == null) return c.Roots = [c.Id];
            c.Roots = [];   // (a cycle of causes: its roots come from the rest)
            var set = new HashSet<int>();
            foreach (var f in c.From) foreach (int r in RootsOf(f)) set.Add(r);
            return c.Roots = [.. set];
        }
        var byId = new Dictionary<int, Cause>();
        void Collect(Cause c) { if (c.From == null) byId[c.Id] = c; else foreach (var f in c.From) if (f.Roots == null || true) { if (byId.ContainsKey(f.Id + 1_000_000_000)) continue; byId[f.Id + 1_000_000_000] = f; Collect(f); } }
        int topVars = 0, noRoot = 0;
        foreach (var (id, c) in _varTop)
        {
            topVars++;
            var rs = RootsOf(c);
            if (rs.Length == 0) { noRoot++; continue; }
            foreach (int r in rs) { Collect(c); roots[r] = roots.TryGetValue(r, out var e) ? (e.C, e.Vars + 1) : (byId.GetValueOrDefault(r) ?? null!, 1); }
        }
        // (the root causes themselves: found by walking each cause's From)
        var rootCause = new Dictionary<int, Cause>();
        var seen = new HashSet<Cause>();
        void Walk(Cause c) { if (!seen.Add(c)) return; if (c.From == null) rootCause[c.Id] = c; else foreach (var f in c.From) Walk(f); }
        foreach (var c in _varTop.Values) Walk(c);
        var ranked = roots.OrderByDescending(kv => kv.Value.Vars).ToList();
        int total = st.Vars.Count;
        Console.Error.WriteLine($"toproots: {topVars} unknown variables of {total}; {rootCause.Count} roots ({rootCause.Values.GroupBy(c => c.Kind).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count()).Aggregate("", (a, b) => a + (a == "" ? "" : ", ") + b)}); {noRoot} in a cause cycle only");
        long cum = 0;
        int rank = 0;
        foreach (var (rid, (_, vars)) in ranked.Take(60))
        {
            cum += vars; rank++;
            var rc = rootCause.GetValueOrDefault(rid);
            Console.Error.WriteLine($"toproots: #{rank} {vars} vars (cumulative covered by union not computed; sum {cum}) [{rc?.Kind}] {rc?.Desc}");
        }
        // (IL2NATIVE_TYPESETS_WHYTOP with TOPROOTS: the cause tree of each unknown variable whose name holds it)
        if (s_whyTop != null)
            foreach (var (id, c) in _varTop)
            {
                if (!st.Vars[id].ToString().Contains(s_whyTop)) continue;
                var shown = new HashSet<Cause>(); int lines = 0;
                void Show(Cause x, int depth)
                {
                    if (lines++ > 400) return;
                    bool again = !shown.Add(x);
                    Console.Error.WriteLine($"whychain: {new string(' ', 2 * Math.Min(depth, 40))}[{x.Kind}] {(x.Desc.Length > 300 ? x.Desc[..300] : x.Desc)}{(again ? " (again)" : "")}");
                    if (!again && x.From != null) foreach (var f in x.From) Show(f, depth + 1);
                }
                Show(c, 0);
            }
        // (how many unknown variables the top n roots reach together)
        foreach (int n in new[] { 1, 5, 10, 20, 50 })
        {
            var top = ranked.Take(n).Select(r => r.Key).ToHashSet();
            int reached = _varTop.Values.Count(c => RootsOf(c).Any(top.Contains));
            Console.Error.WriteLine($"toproots: the top {n} roots reach {reached} of {topVars} unknown variables");
        }
    }

    static readonly string? s_whyTop = Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_WHYTOP") is { Length: > 0 } w ? w : null;

    /// <summary>A field's or a static's address reached what the solve cannot follow (an intrinsic's arithmetic, a span
    /// made over it, a pointer, a method whose address parameter is unknown): its memory may be read and written
    /// through references the solve cannot place, the Slot keys. From now on its reads see the Slots' stores and the
    /// Slot reads see its stores. Element keys escape the same way. Every way an
    /// element address is made or moves, followed (the address set keeps Elem(e)) or escaping Elem(e) at the operand:
    ///   followed: ldelema and stelem/ldelem (AddrOf's element case); MemoryMarshal.GetArrayDataReference and the array-model
    ///     intrinsics (Elem keys); Unsafe.As/AsRef over an element ref (a forward); a ref stored into a ref field (Span's and
    ///     ReadOnlySpan's _reference, StFld k==1 into a ByRefType field) and read back (the field's address set); a call's
    ///     address argument (AddrParam), a return, a phi, a comparison;
    ///   escaping at the operand (Follows false): Unsafe.Add/Subtract/AddByteOffset and other arithmetic on the ref, conv to a
    ///     pointer or pinning, Memory&lt;T&gt; over an array (an object and an index, read back by its span: the array reference, not an
    ///     element address, so the elements are reached by ldelema or Span again), a delegate Invoke's address argument, any
    ///     intrinsic whose first ref it does not write through; a phi that joins it with an unknown address (_lostAddrs);
    ///   Unsafe.As over the array reference itself (object[] as T[]): its element stores are Elem(T) stores, which alias Elem(object)
    ///     by ReinterpretAliases in KeysMayAlias0 (unchanged, not cut by the Slot rule below);
    ///   raw stores: [RawStores("elements")] writes Elem keys and RawRefStore makes every slot unknown, the same channels a field
    ///     reaches, so the field rule's argument covers elements.
    /// Coarse by design: an Elem key is per element type, so one escaping object[] element address escapes Elem(object) everywhere.</summary>
    void EscapeKeys(State st, IdSet? keys, Action<MethodDesc> enqueue)
    {
        if (keys is not { } ks) return;
        if (t_fx is { } fx) { fx.Ops.Add(new FxOp(FxKind.Escape, default, ks, false, 0)); return; }
        ks = EscapeSiblings(ks);
        foreach (int k in ks.Items)
        {
            if (k == LocalKey) continue;
            var key = Keys[k];
            // (a frame variable's key, with the per-local keys: its memory may be read through a reference the solve
            // cannot place, a Slot read, which from now on sees its stores; its own reads see the Slots and the frame
            // slot already, ReadLocal)
            if (key.Kind is not (KeyKind.Field or KeyKind.Static) && key.Kind != KeyKind.Elem && !(!s_noLocalKeys && IsLocalVarKey(key))) continue;
            int id = VarId(st, new Var(VarKind.Key, null, 0, key));
            if (!st.Escaped.Add(id)) continue;
            // (it aliases the Slots now: its own alias list is made again, the Slots' writers' lists too, and it joins
            // the slot-like keys the Slot reads see; its readers and theirs run again)
            if (_aliasesOf.TryGetValue(id, out var own)) { own.Ids.Clear(); own.Seen = 0; _aliasesReset?.Add(id); }
            _aliasesOfWrite.Clear();
            st.SlotLike.Add(id);
            Notify(st, id, enqueue);
            foreach (int rk in ReadersOfWrite(st, id)) Notify(st, rk, enqueue);
        }
    }

    /// <summary>A byref operand of a node the solve follows: a read or a write through it, a call's argument (its
    /// address parameter), a return, a phi, a forward (Unsafe.As, AsRef), the reference-slot methods, a field's address
    /// inside the struct it names, a comparison. Any other use lets the address go where the solve cannot follow.</summary>
    bool Follows(MethodDesc m, FNode n, int k)
    {
        switch (n.Op)
        {
            case Opc.LdInd or Opc.LdObj or Opc.InitObj when k == 0: return true;
            case Opc.StInd when k == 0: return true;
            case Opc.Phi or Opc.Ret or Opc.Cmp: return true;
            case Opc.LdFldA or Opc.LdFld when k == 0: return true;
            case Opc.StFld when k == 0: return true;
            // (a reference stored into a ref field: the field's address set takes it)
            case Opc.StFld when k == 1 && n.X is FieldDesc rf && rf.FieldType is ByRefType: return true;
            case Opc.NewObj: return true;
            case Opc.Call when n.X is MethodDesc cm:
            {
                if (RefSlotApi(cm) != null && k == 0) return true;
                // (an address given to a delegate's Invoke: Invoke has no body, so no AddrParam carries the address on to the
                // stores through it. Its targets are external methods, whose stores through a ref parameter go to Slot(T).
                // The address escapes, so its field's readers see those stores)
                if (cm.OwningType.IsDelegate && Il2Native.IL.Lower.IlCompiler.IsDelegateInvoke(cm)) return false;
                if (!IsIntrinsic(m, cm)) return true;
                if (cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && cm.GetName() is "As" or "AsRef" or "AreSame" or "IsNullRef") return true;
                return IntrinsicSignatures.WritesThroughFirstRef(cm) && k == 0;
            }
        }
        return false;
    }


    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? ReadVar(State st, Var v, MethodDesc reader)
    {
        if (t_fx is { } fx) { int h = Handle(st, fx, v); Reg(st, fx, h); NoteRead(h); return SetOfH(st, fx, h); }
        int id = VarId(st, v);
        st.Readers[id].Add(ReaderState(reader));
        NoteRead(id);
        if (s_topRoots && st.Sets[id] == null) _readTops.Add(VarCause(st, id));
        return st.Sets[id];
    }

    bool? _anyUnsafeAs;
    readonly Dictionary<(MemKey, MemKey), bool> _aliasCache = new();

    /// <summary>The freeze stage (FreezeForJobs): what KeysMayAlias0 makes once on first ask, made before the jobs (whether the program
    /// reinterprets references, the list of its reinterpretations and the any-container masks), so a job only reads them.</summary>
    void FreezeAliasForJobs()
    {
        _anyUnsafeAs ??= Methods.Items.Any(m => Summary(m) is { } su && su.Aliased.Count > 0);
        if (_anyUnsafeAs == true) RelMasks(null, Reinterpretations(), _host.DispatchDefs);
    }

    /// <summary>A write to slot-like key w may reach what a read of key r sees (RefStores' rule, by types).</summary>
    bool KeysMayAlias(MemKey r, MemKey w)
    {
        // (a pure function of the two keys; in a lowering job filled in the job's own layer, JobLayer)
        if (_aliasCache.TryGet((r, w), out var known)) return known;
        return _aliasCache.Put((r, w), KeysMayAlias0(r, w));
    }

    Dictionary<long, bool> _aliasById = new();

    /// <summary>KeysMayAlias of two key variables, by their ids (an element store reaches elements only: no lookup).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] bool KeysMayAlias(State st, int rid, int wid)
    {
        MemKey r = st.Vars[rid].Key, w = st.Vars[wid].Key;
        // (an escaped frame variable's key (EscapeKeys) reaches the reads through references the solve cannot place, of
        // any reference type (the read's static type filters); a frame variable's own read sees the Slots in ReadLocal)
        if (w.Kind == KeyKind.Var) return r.Kind == KeyKind.Slot && r.Target is TypeDesc { IsValueType: false };
        if (r.Kind == KeyKind.Var) return false;
        if (w.Kind == KeyKind.Elem && r.Kind is KeyKind.Field or KeyKind.Static) return false;
        // (a field or a static and a Slot: the same memory only once the field's address escaped; two fields never)
        bool rf = r.Kind is KeyKind.Field or KeyKind.Static, wf = w.Kind is KeyKind.Field or KeyKind.Static;
        if (rf && wf) return false;
        if (rf && w.Kind == KeyKind.Slot && !st.Escaped.Contains(rid)) return false;
        if (wf && r.Kind == KeyKind.Elem) return false;
        // (an element and a Slot, the same memory only once the element's address escaped; a Slot read still sees
        // every element write, an over-approximation of reads)
        if (r.Kind == KeyKind.Elem && w.Kind == KeyKind.Slot && !st.Escaped.Contains(rid)) return false;
        long k = (long)rid << 32 | (uint)wid;
        // (a function of the two keys: in a job the job's own entry; a token read on this thread, the token store's, AliasByIdNow)
        var byId = AliasByIdNow;
        if (byId.TryGet(k, out var known)) return known;
        return byId.Put(k, KeysMayAlias(r, w));
    }

    readonly Dictionary<IdSet, TypeDesc[]?> _elemsOfSet = new();
    List<(TypeDesc From, TypeDesc To)>? _reinterpretations;

    List<(TypeDesc From, TypeDesc To)> Reinterpretations()
    {
        if (_reinterpretations != null) return _reinterpretations;
        var list = new List<(TypeDesc, TypeDesc)>();
        var seen = new HashSet<(TypeDesc, TypeDesc)>();
        var constructed = Constructed;
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
                foreach (var (from, to) in su.AliasedPairs)
                {
                    if (from.IsValueType || to.IsValueType || from.IsPointer || to.IsPointer || from.IsByRef || to.IsByRef) continue;
                    if (!seen.Add((from, to))) continue;
                    bool related = from.CanCastTo(to) || to.CanCastTo(from);
                    if (!related || !constructed.Any(c => c.CanCastTo(to))) list.Add((from, to));
                }
        return _reinterpretations = list;
    }

    static TypeDesc? ContainerOf(MemKey k) => k.Kind switch
    {
        KeyKind.Field or KeyKind.Static => ((FieldDesc)k.Target!).OwningType,
        KeyKind.Elem => ((TypeDesc)k.Target!).Context.GetArrayType((TypeDesc)k.Target!),
        _ => null,
    };

    bool ReinterpretAliases(MemKey r, MemKey w)
    {
        var list = Reinterpretations();
        if (list.Count == 0) return false;
        var cr = ContainerOf(r); var cw = ContainerOf(w);
        var casts = _host.DispatchDefs;
        // (each container's relation to every pair's two sides, as bit masks over the list, made once per container: the same answer as
        // (each container's relation to every pair's two sides, as bit masks over the list, made once per container)
        var (rFrom, rTo) = RelMasks(cr, list, casts);
        var (wFrom, wTo) = RelMasks(cw, list, casts);
        for (int i = 0; i < rFrom.Length; i++)
            if ((rFrom[i] & wTo[i]) != 0 || (rTo[i] & wFrom[i]) != 0) return true;
        return false;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, (ulong[] From, ulong[] To)> _relMasks = new();
    (ulong[] From, ulong[] To)? _relAll;
    // (the casts asked directly: each pair is asked once per container, and keeping every answer in the casts' memo was most of the
    // groups step's alias checks on the self-compile)

    /// <summary>For a container (null: any), the pairs of the reinterpretation list whose From (To) side it may be: Rel's answers as bits.</summary>
    (ulong[] From, ulong[] To) RelMasks(TypeDesc? c, List<(TypeDesc From, TypeDesc To)> list, Il2Native.IL.Lower.DispatchIndex.Defs casts)
    {
        int words = (list.Count + 63) >> 6;
        if (c == null)
        {
            if (_relAll is { } all) return all;
            var a = new ulong[words];
            for (int i = 0; i < list.Count; i++) a[i >> 6] |= 1UL << (i & 63);
            return (_relAll = (a, a)).Value;
        }
        if (_relMasks.TryGetValue(c, out var known)) return known;
        var from = new ulong[words]; var to = new ulong[words];
        for (int i = 0; i < list.Count; i++)
        {
            var (f, t) = list[i];
            if (c.CanCastTo(f) || f.CanCastTo(c)) from[i >> 6] |= 1UL << (i & 63);
            if (c.CanCastTo(t) || t.CanCastTo(c)) to[i >> 6] |= 1UL << (i & 63);
        }
        return _relMasks[c] = (from, to);
    }

    bool KeysMayAlias0(MemKey r, MemKey w)
    {
        if (r == w) return true;
        // (an element store writes elements only: a field read never sees one, but a read through a reference the solve
        // cannot place, a Slot, may be of an element: a span over an array)
        if (w.Kind == KeyKind.Elem && r.Kind is KeyKind.Field or KeyKind.Static) return false;
        var rt = r.Kind switch { KeyKind.Field or KeyKind.Static => ((FieldDesc)r.Target!).FieldType, KeyKind.Elem or KeyKind.Slot => (TypeDesc)r.Target!, _ => null };
        var wt = w.Kind is KeyKind.Field or KeyKind.Static ? ((FieldDesc)w.Target!).FieldType : (TypeDesc)w.Target!;
        if (rt == null) return false;
        if (rt == wt) return true;
        if (rt.IsValueType || wt.IsValueType || rt.IsPointer || wt.IsPointer || rt.IsByRef || wt.IsByRef) return false;
        _anyUnsafeAs ??= Methods.Items.Any(m => Summary(m) is { } su && su.Aliased.Count > 0);
        // (Unsafe.As: before, every reference key aliased every other once the program had one. Now only the keys of
        // the objects a reinterpretation joins: a view of an object as a class that no object has or no object of the
        // operand's type is, Array as RawData. A downcast to a type with instances is a cast the code trusts, as the
        // sets' flow through Unsafe.As does)
        if (_anyUnsafeAs == true && ReinterpretAliases(r, w)) return true;
        if (rt.IsInterface || wt.IsInterface || rt.IsObject || wt.IsObject || rt.IsGenericParameter || wt.IsGenericParameter) return true;
        var casts = _host.DispatchDefs;
        return casts.CanCast(rt, wt) || casts.CanCast(wt, rt);
    }

    /// <summary>A read of a key: the key's set and those of the slot-like keys that may alias it, kept to the types the
    /// read's static type admits.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? ReadKey(State st, MemKey k, TypeDesc? staticType, MethodDesc reader)
    {
        if (t_fx is { } fx)
        {
            int h = Handle(st, fx, new Var(VarKind.Key, null, 0, k));
            Reg(st, fx, h); NoteRead(h); RegKey(st, fx, h);
            IdSet? a0 = SetOfH(st, fx, h);
            foreach (int s in AliasesA(st, h, k)) { if (a0 == null) break; a0 = Join(a0, st.Sets[s]); }
            return Filter(a0, staticType);
        }
        int id = VarId(st, new Var(VarKind.Key, null, 0, k));
        st.Readers[id].Add(ReaderState(reader));
        NoteRead(id);
        if (st.ReadKeys.Add(id)) st.ReadKeyList.Add(id);
        IdSet? acc = st.Sets[id];
        if (s_topRoots && acc == null) _readTops.Add(VarCause(st, id));
        foreach (int s in AliasesOf(st, id))
        {
            if (acc == null) break;
            acc = Join(acc, st.Sets[s]);
            if (s_topRoots && acc == null) _readTops.Add(st.Sets[s] == null ? VarCause(st, s) : ReadCapCause(st, id, s, reader));
        }
        return Filter(acc, staticType);
    }

    /// <summary>The types of a set that a static type admits (all of it for object or no type).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? Filter(IdSet? s, TypeDesc? t)
    {
        // (unknown: every constructed type the static type admits, when they are few: the cone the static type gives)
        if (s == null) return ConeSet(t);
        if (s is not { } set || t == null || t.IsObject || set.IsEmpty) return s;
        var cone = ConeIds(t);
        var items = set.Items;
        int kept = 0;
        foreach (int i in items) if (Array.BinarySearch(cone, PseudoD(i)) >= 0) kept++;
        if (kept == items.Length) return s;
        var keep = new int[kept];
        int k = 0;
        foreach (int i in items) if (Array.BinarySearch(cone, PseudoD(i)) >= 0) keep[k++] = i;
        return Pool.OfSorted(keep);
    }

    Dictionary<TypeDesc, IdSet?> _coneSets = new();

    /// <summary>A static type's cone as a set, or null (no type, or more than Cap types).</summary>
    IdSet? ConeSet(TypeDesc? t)
    {
        if (t == null || t.IsObject || t.IsPointer || t.IsByRef || t.IsGenericParameter) return null;
        if (t.IsValueType) t = t.IsNullable ? t.Instantiation[0] : t;
        var coneSets = ConeSetsNow;
        if (coneSets.TryGet(t, out var r)) return r;
        var cone = t.IsValueType ? (Exact(t) is { } e ? e.Items.ToArray() : []) : UnknownConeIds(t);
        r = cone.Length > (_tokMode ? s_tokCap : s_cap) ? null : Pool.Of(cone);
        return coneSets.Put(t, r); // (a function of the type and the mode: in a job its own entry, JobLayer)
    }

    Dictionary<TypeDesc, int>? _allIndex;

    readonly Dictionary<TypeDesc, IdSet?> _exact = new();

    IdSet? Exact(TypeDesc? t)
    {
        if (t == null) return null;
        // (a box of __UniversalCanon is a box of a value type known at run time only: no exact set)
        if (Kinds.IsUniversal(t)) return null;
        if (t.IsNullable) t = t.Instantiation[0];
        if (_allIndex == null) { _allIndex = new(); for (int i = 0; i < _all!.Length; i++) _allIndex[_all[i]] = i; }
        if (_exact.TryGet(t, out var known)) return known;
        return _exact.Put(t, _allIndex.TryGetValue(t, out int x) ? Pool.Of(x) : null);
    }

    /// <summary>A field's or a static's key for the type sets: the field as instantiated (List&lt;int&gt;._items apart
    /// from List&lt;string&gt;._items), not its typical definition.</summary>
    static MemKey FKey(FieldDesc f) => new(f.IsStatic ? KeyKind.Static : KeyKind.Field, f);

    /// <summary>The key a field's, a static's or an element's address names, or null.</summary>
    static MemKey? AddressKeyOf<T>(T addr) where T : IIrNode<T> => addr.Op switch
    {
        Opc.LdFldA or Opc.LdSFldA when addr.X is FieldDesc f => FKey(f),
        Opc.LdElemA when addr.ArgCount > 0 && addr.Arg(0).Type is ArrayType at => MemKey.Elem(at.ElementType),
        _ => null,
    };

    // ---- holder keys. A reference field of a class that more than one constructed type holds is
    // split by the holder's exact type: a store x.f = v writes the key (f, h) for each exact type h x may be (the wild key when x's set
    // is unknown), and a read x.f reads those of x's set joined with the wild key, so the groups' hub of (f, h) holds only what was
    // stored into the f of an h. A method's own-parameter stores (this.f = p: a constructor, a setter, an Init method) are applied at
    // each call instead, with that call's receiver and argument (ParamStores), not in the body, where `this` and p are the union over
    // every caller. The field's own key (FKey) still takes every store, so the readers that ask it (FieldHolds, the threads' sharing)
    // see what they saw. The keys are the field's typical definition and the holder's type index: the canonical code of a generic class
    // (Container<__Canon, __Canon>) writes the key of the instantiated holder its receiver is, which is the one the groups read.
    static readonly string? s_holderTrace = Environment.GetEnvironmentVariable("IL2NATIVE_HOLDER_TRACE") is { Length: > 0 } ht ? ht : null;
    readonly Dictionary<MethodDesc, (FieldDesc F, int P)[]> _paramStores = new();
    readonly Dictionary<FieldDesc, bool> _splitField = new();
    Dictionary<TypeDesc, int>? _holderCount;
    readonly Dictionary<(int, TypeDesc), bool> _holds = new();

    /// <summary>A method's own-parameter stores into its own object: (field, parameter number, this is 0) for each `StFld f [Arg 0, Arg p]`
    /// of its body whose field is split (<see cref="InitPatternField"/>). Applied at the method's calls (WriteParamStores) instead of in
    /// its body.</summary>
    (FieldDesc F, int P)[] ParamStores(MethodDesc m)
    {
        if (_paramStores.TryGetValue(m, out var r)) return r;
        // (a method the solve does not cover has none: nothing to keep)
        if (!Covers(m)) return [];
        JobLayer.AssertShared("TypeSets.ParamStores"); // (the solve's and the groups' solve's: never in a job)
        return _paramStores[m] = ParamStores0(m);
    }

    /// <summary>ParamStores made (the body and the split fields alone: a pure function of the method).</summary>
    (FieldDesc F, int P)[] ParamStores0(MethodDesc m)
    {
        var l = new List<(FieldDesc, int)>();
        if (!m.Signature.IsStatic && !m.OwningType.IsValueType && Covers(m) && FlatBody(m) is { } body)
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (IsParamStore(n) is { } ps && InitPatternField(ps.F) && !l.Contains(ps)) l.Add(ps);
        return [.. l];
    }

    /// <summary>(Groups.cs's setter sites) The method's parameter stores are applied at its calls: something outside the IR
    /// cannot call it (no ldftn, no runtime entry, no finalizer), so every call is one the IR shows.</summary>
    internal bool ParamStoresAtCalls(MethodDesc m) => !_tokMode && _externalParams != null && !_externalParams.Contains(m);

    /// <summary><see cref="ParamStores"/> for Groups.cs.</summary>
    internal (FieldDesc F, int P)[] ParamStoresOf(MethodDesc m) => ParamStores(m);

    /// <summary>`StFld f [Arg 0, Arg p]` of a reference parameter p &gt; 0 into an instance field: (f, p); else null.</summary>
    static (FieldDesc F, int P)? IsParamStore<T>(T n) where T : IIrNode<T> =>
        n.Op == Opc.StFld && n.X is FieldDesc f && !f.IsStatic && n.ArgCount > 1 && n.Arg(0).Op == Opc.Arg && n.Arg(0).I == 0 && n.Arg(0).Kind == VK.Ref
        && n.Arg(1).Op == Opc.Arg && n.Arg(1).Kind == VK.Ref && n.Arg(1).I > 0 ? (f, (int)n.Arg(1).I) : null;

    /// <summary>The key of the field for the objects of one exact type (a constructed type's index), or for any (the wild key,
    /// int.MaxValue): the field's typical definition, so that every instantiation's code, canonical or not, names the same key for
    /// the same holder.</summary>
    internal static MemKey HolderKey(FieldDesc f, int typeIndex) => new(KeyKind.Field, f.GetTypicalFieldDefinition(), typeIndex == int.MaxValue ? int.MaxValue : typeIndex + 1);

    /// <summary>The field's keys are split by the holder's exact type: a reference field (not a struct, not a pointer) of a class that
    /// more than one constructed type holds, whose address is never taken and that reflection cannot set. (The name is the old one,
    /// "constructor init pattern", which Groups.cs asks to build one hub per holder type.)</summary>
    internal bool InitPatternField(FieldDesc f)
    {
        if (_tokMode) return false;
        if (_splitField.TryGet(f, out bool known)) return known;
        bool ok = false;
        string why = "";
        try
        {
            var typical = MemKey.Field(f);
            var ft = f.FieldType;
            if (f.IsStatic || f.OwningType.IsValueType || ft.IsValueType || ft.IsPointer || ft.IsByRef || ft.IsFunctionPointer) why = "not a reference field of a class";
            else if (f.OwningType is MetadataType ot && IsDelegateBase(ot)) why = "a delegate's field";
            else if (ReflectionSettable(f)) why = "reflection can set it";
            else if (StoreIdx.AddrFields.Contains(typical)) why = "its address is taken";
            else if (HolderCount(f.OwningType) < 2) why = "one holder type";
            else ok = true;
        }
        catch (Exception e) { ok = false; why = e.Message; }
        if (s_holderTrace != null && f.ToString()!.Contains(s_holderTrace, StringComparison.Ordinal)) Console.Error.WriteLine("holder: " + f + (ok ? " split, " + HolderCount(f.OwningType) + " holder types" : " not split: " + why));
        return _splitField.Put(f, ok);
    }

    /// <summary>The constructed classes that hold the fields of a class (any instantiation of its definition is among their bases).</summary>
    int HolderCount(TypeDesc owner)
    {
        return HolderCounts().GetValueOrDefault(owner.GetTypeDefinition());
    }

    /// <summary>The holder counts by class definition, made once: in the freeze stage (FreezeReads) before the lowering jobs ask, not by
    /// the first job that asks.</summary>
    Dictionary<TypeDesc, int> HolderCounts()
    {
        if (_holderCount is { } made) return made;
        var counts = new Dictionary<TypeDesc, int>();
        foreach (var t in _all!)
        {
            if (t.IsValueType || t is ArrayType || t.IsInterface) continue;
            for (var b = (TypeDesc?)t; b != null; b = b.BaseType)
            {
                var d = b.GetTypeDefinition();
                counts[d] = counts.GetValueOrDefault(d) + 1;
            }
        }
        return _holderCount = counts;
    }

    /// <summary>The constructed type of this index has the field (its definition's class is among its bases): a store through a
    /// reinterpretation (Unsafe.As) to a type without it writes the wild key.</summary>
    bool HoldsField(int typeIndex, FieldDesc f)
    {
        if (typeIndex >= _all!.Length) return false;
        var owner = f.OwningType.GetTypeDefinition();
        if (_holds.TryGet((typeIndex, owner), out bool known)) return known;
        bool r = false;
        for (var b = (TypeDesc?)_all[typeIndex]; b != null && !r; b = b.BaseType) r = b.GetTypeDefinition() == owner;
        return _holds.Put((typeIndex, owner), r);
    }

    /// <summary>A store of a value set into a split field of the objects of a holder set: the key of each exact holder type, the wild key
    /// for an unknown holder set or a holder without the field.</summary>
    void WriteHolders(State st, FieldDesc f, IdSet? holders, IdSet? val, Action<MethodDesc> enqueue)
    {
        if (Real(holders) is not { } hs) { Write(st, new Var(VarKind.Key, null, 0, HolderKey(f, int.MaxValue)), val, enqueue); return; }
        foreach (int h in hs.Items) Write(st, new Var(VarKind.Key, null, 0, HoldsField(h, f) ? HolderKey(f, h) : HolderKey(f, int.MaxValue)), val, enqueue);
    }

    /// <summary>A read of a split field through objects of a holder set: the wild key and the key of each exact holder type.</summary>
    IdSet? ReadHolders(State st, FieldDesc f, IdSet holders, TypeDesc? staticType, MethodDesc reader)
    {
        IdSet? acc = ReadKey(st, HolderKey(f, int.MaxValue), staticType, reader);
        foreach (int h in Real(holders).Items) { if (acc == null) break; if (HoldsField(h, f)) acc = Join(acc, ReadKey(st, HolderKey(f, h), staticType, reader)); }
        return acc;
    }

    /// <summary>A store in a body: `StFld f [x, v]` of a split field writes the holder keys of x's set, unless it is one of the method's own
    /// parameter stores, which its calls apply (a method something outside the IR may call applies them here too: its `this` is unknown,
    /// so the wild key).</summary>
    void WriteFieldHolders(State st, MethodDesc m, FNode n, Func<FNode, IdSet?> of, Action<MethodDesc> enqueue)
    {
        if (n.X is not FieldDesc f || n.ArgCount < 2 || n.A[1].Kind != VK.Ref || !InitPatternField(f)) return;
        if (IsParamStore(n) is { } ps && !_externalParams!.Contains(m) && ParamStores(m).Contains(ps)) return;
        WriteHolders(st, f, n.A[0].Kind == VK.Ref ? of(n.A[0]) : null, of(n.A[1]), enqueue);
    }

    /// <summary>A call's parameter stores: each own-parameter store of the callee goes to the keys of the receiver's exact types (newobj:
    /// the allocated type; a virtual call: the receiver's types that dispatch to this target) with this call's argument.</summary>
    void WriteParamStores(State st, FNode n, MethodDesc target, IdSet? holders, int argShift, Action<MethodDesc> enqueue, Func<FNode, IdSet?> of)
    {
        if (_tokMode) return;
        var stores = ParamStores(target);
        if (stores.Length == 0) return;
        foreach (var (f, p) in stores)
        {
            int ai = p + argShift;
            if (ai < 0 || ai >= n.ArgCount || n.A[ai].Kind != VK.Ref) continue;
            WriteHolders(st, f, holders, of(n.A[ai]), enqueue);
        }
    }

    /// <summary>The receiver types of a virtual call that dispatch to one of its targets (null: unknown, or no receiver set).</summary>
    IdSet? DispatchedTo(MethodDesc slot, MethodDesc target, IdSet? receivers)
    {
        if (Real(receivers) is not { } rs) return null;
        var keep = new List<int>();
        foreach (int i in rs.Items) if (_host.Resolve(TypeOfId(i), slot) == target) keep.Add(i);
        return keep.Count == rs.Count ? rs : Pool.Of(keep);
    }

    /// <summary>An array element's address the solve can place:
    /// MemoryMarshal.GetArrayDataReference&lt;T&gt;(T[]) is element 0 of the array, Elem(T). Its IL goes through
    /// Array.RawData's byte field, whose key no element read sees, so a write through it was missed by the element
    /// reads (seen only through the Slot keys that field's escape joins). Null: not one.</summary>
    IdSet? ElementAddress(MethodDesc m, FNode a, MethodDesc cm, State st, Dictionary<int, IdSet?> addrs)
    {
        if (IsArrayDataReference(cm) is { } et) return Pool.Of(Keys.Intern(MemKey.Elem(et)));
        if (ElementArithmetic(m, cm) && a.ArgCount > 0 && IsRef(a.A[0]) && AddrOf(m, a.A[0], st, addrs) is { } inner)
        {
            // (the address of an [InlineArray] struct field moved on to one of its elements, which the compiler writes as
            // Unsafe.Add(ref Unsafe.As<TBuffer, TElement>(ref buffer), i): the struct's one declared field, whichever element)
            if (InlineElements(inner) is { } ie) return ie;
        }
        return null;
    }

    /// <summary>Unsafe.Add, Subtract, AddByteOffset and SubtractByteOffset on a ref T (intrinsics or calls): of an address that
    /// is only array elements, the same arrays' elements (an array is one block; a field's address moved on could be
    /// another field's, so only elements).</summary>
    bool ElementArithmetic(MethodDesc m, MethodDesc cm) => cm.OwningType is MetadataType { } ut && ut.GetName() == "Unsafe" && ut.GetNamespace() == "System.Runtime.CompilerServices"
        && cm.GetName() is "Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset" && cm.Signature.Length == 2 && cm.Signature[0] is ByRefType;

    /// <summary>Every key of the set is an array element or the field of a struct marked [InlineArray] (one declared field, repeated
    /// Length times): the keys of the elements they name (an element's own; the struct's declared field for the field), else null.</summary>
    IdSet? InlineElements(IdSet keys)
    {
        if (keys.IsEmpty) return null;
        var ids = new List<int>();
        foreach (int k in keys.Items)
        {
            if (k == LocalKey) return null;
            var key = Keys[k];
            if (key.Kind == KeyKind.Elem) { ids.Add(k); continue; }
            if (key.Kind != KeyKind.Field || key.Target is not FieldDesc f || f.IsStatic || f.FieldType is not MetadataType { IsValueType: true, IsInlineArray: true } st) return null;
            FieldDesc? only = null;
            foreach (var x in st.GetFields()) { if (x.IsStatic) continue; if (only != null) return null; only = x; }
            if (only == null || Kinds.Of(only.FieldType) != VK.Ref) return null;
            ids.Add(Keys.Intern(FKey(only)));
        }
        return Pool.Of(ids);
    }

    /// <summary>MemoryMarshal.GetArrayDataReference&lt;T&gt;(T[]): T; else null.</summary>
    static TypeDesc? IsArrayDataReference(MethodDesc cm) =>
        cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.GetName() == "GetArrayDataReference" && cm.Signature.Length == 1 && cm.Signature[0] is ArrayType
        && cm.OwningType is MetadataType { } t && t.GetName() == "MemoryMarshal" && t.GetNamespace() == "System.Runtime.InteropServices" ? cm.Instantiation[0] : null;

    // The per-local keys (on by default): a frame variable whose address is taken has a key of its own (LocalVarKey), so an `out var`
    // local reads what was stored into it. IL2NATIVE_LOCAL_KEYS=0: off, the rule before (one key for every frame, reads of it unknown).
    static readonly bool s_noLocalKeys = Environment.GetEnvironmentVariable("IL2NATIVE_LOCAL_KEYS") == "0";
    readonly Dictionary<int, TypeDesc?> _localTypes = new();

    /// <summary>The key of a frame variable whose address is taken (Var, the method, the slot): what is stored through its address
    /// goes there, and a load of the variable, or a read through its address, reads it with the fields of its type and the slots of the
    /// type read (a store through an address the solve could not place goes to the slots).</summary>
    int LocalVarKey(MethodDesc m, int slot, TypeDesc? type)
    {
        int id = Keys.Intern(new MemKey(KeyKind.Var, m, slot));
        // (in a lowering job the key may be the job's own (KeyTable), its id another job's too: the entry is the job's own, JobLayer)
        if (!_localTypes.Has(id)) { if (InRoundEval) throw new SerialOnly(); _localTypes.Put(id, type); }
        return id;
    }

    static bool IsLocalVarKey(MemKey k) => k.Kind == KeyKind.Var && k.Target != null;

    readonly Dictionary<TypeDesc, FieldDesc[]> _refFieldsOf = new();
    FieldDesc[] RefFieldsOf(TypeDesc t)
    {
        if (_refFieldsOf.TryGet(t, out var r)) return r;
        var l = new List<FieldDesc>();
        var seen = new HashSet<TypeDesc>();
        void Walk(TypeDesc x)
        {
            if (!x.IsValueType || x is not MetadataType mt || !seen.Add(x)) return;
            foreach (var fd in mt.GetFields())
            {
                if (fd.IsStatic) continue;
                if (fd.FieldType.IsValueType) Walk(fd.FieldType);
                else if (Il2Native.IL.Ir.Kinds.Counted(fd.FieldType)) l.Add(fd);
            }
        }
        Walk(t);
        return _refFieldsOf.Put(t, [.. l]);
    }

    /// <summary>A read of a frame variable's key: the key, the reference fields of the variable's type (a field's address names the
    /// field's own key, not the variable's), and the slots of the type read.</summary>
    IdSet? ReadLocal(State st, int keyId, TypeDesc? readType, TypeDesc? staticType, MethodDesc reader)
    {
        IdSet? acc = ReadKey(st, Keys[keyId], staticType, reader);
        bool escaped = st.Ids.TryGetValue(new Var(VarKind.Key, null, 0, Keys[keyId]), out int vid) && st.Escaped.Contains(vid);
        if (acc != null && _localTypes.TryGet(keyId, out var lt) && lt != null)
            foreach (var fd in RefFieldsOf(lt))
            {
                acc = Join(acc, ReadKey(st, FKey(fd), staticType, reader));
                // (an escaped variable's fields may have been written through references the solve cannot place: an
                // inline array's elements through Unsafe.Add)
                if (escaped && acc != null) acc = Join(acc, ReadKey(st, MemKey.Slot(fd.FieldType), staticType, reader));
                if (acc == null) break;
            }
        // (an escaped variable may be the slot a [RawStores("frame")] method stores into: TypeInfo.Set's QCall result)
        if (escaped && acc != null) acc = Join(acc, ReadKey(st, Keys[FrameKey], staticType, reader));
        // (a variable whose address went where the solve cannot follow may have been written through a reference it
        // cannot place: the Slots of the type read; one whose every address is known, only through them)
        if (escaped && acc != null)
        {
            if (readType == null) return null;
            acc = Join(acc, ReadKey(st, MemKey.Slot(readType), staticType, reader));
        }
        return acc;
    }

    int _frameKey = -1;
    /// <summary>With the per-local keys, the key of what [RawStores("frame")] methods store into a caller's frame variable
    /// (one whose address went where the solve cannot follow: an escaped variable's read sees it).</summary>
    int FrameKey => _frameKey >= 0 ? _frameKey : _frameKey = Keys.Intern(MemKey.Var(-2));

    int _localKey = -1;
    /// <summary>The key id that stands for the method's own frame variables (a LocA): writes through it are the
    /// variable's, whose reads are unknown already.</summary>
    int LocalKey => _localKey >= 0 ? _localKey : _localKey = Keys.Intern(MemKey.Var(-1));

    static bool IsRef<T>(T n) where T : IIrNode<T> => n.Kind == VK.Ptr && n.Type is ByRefType;
    static bool HasByRef(FNode n) { foreach (var a in n.A) if (IsRef(a)) return true; return false; }

    /// <summary>A reference's address set: the key ids it may point at, or null (unknown: a raw pointer, address
    /// arithmetic, an intrinsic it does not know).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? AddrOf(MethodDesc m, FNode a, State st, Dictionary<int, IdSet?> addrs)
    {
        if (addrs.TryGetValue(a.Id, out var known))
        {
            // (a memoised address: the variables it read count as the asking node's reads too)
            if (_addrDeps.TryGetValue(a.Id, out var deps)) foreach (int d in deps) NoteRead(d);
            return known;
        }
        var mine = new List<int>();
        _addrCollect.Add(mine);
        IdSet? r;
        switch (a.Op)
        {
            case Opc.LdFldA or Opc.LdSFldA or Opc.LdElemA when AddressKeyOf(a) is { } k: r = Pool.Of(Keys.Intern(k)); break;
            case Opc.LocA: r = LocalAddress(m, a) ?? (s_noLocalKeys ? Pool.Of(LocalKey) : Pool.Of(LocalVarKey(m, (int)a.I, (a.Type as ByRefType)?.ParameterType))); break;
            // (a ref field's value: the addresses stored into that field, whichever span or struct holds it)
            case Opc.LdFld when IsRef(a) && a.X is FieldDesc rf && rf.FieldType is ByRefType: r = ReadVar(st, new Var(VarKind.Key, null, 0, FKey(rf)), m); break;
            case Opc.Arg when IsRef(a): r = ReadVar(st, new Var(VarKind.AddrParam, m, (int)a.I, default), m); break;
            case Opc.Call when a.X is MethodDesc cm && IsRef(a) && ElementAddress(m, a, cm, st, addrs) is { } ea: r = ea; break;
            case Opc.Call when a.X is MethodDesc cm && IsRef(a) && SpanElementAddress(cm, a, x => AddrOf(m, x, st, addrs)) is { } sa: r = sa; break;
            case Opc.Call when a.X is MethodDesc cm && IsRef(a):
            {
                var su = Summary(m);
                if (IsIntrinsic(m, cm))
                    // (Unsafe.As<TFrom, TTo>(ref), Unsafe.AsRef: the same place, seen as another type)
                    r = cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && cm.GetName() is "As" or "AsRef" && a.ArgCount == 1 && IsRef(a.A[0]) ? AddrOf(m, a.A[0], st, addrs) : null;
                else r = (CallKind)a.Sub == CallKind.Direct ? ReadVar(st, new Var(VarKind.AddrRet, cm, 0, default), m) : null;
                break;
            }
            case Opc.Phi when IsRef(a):
            {
                addrs[a.Id] = IdSet.Empty; // (a cycle through phis: what the others add)
                IdSet? acc = IdSet.Empty;
                // (with the per-local keys, the known addresses joined with an unknown one go where the solve cannot follow:
                // they escape, after the evaluation, so that a read through the phi, a Slot read, sees their stores)
                IdSet lostKnown = IdSet.Empty;
                foreach (var x in a.A)
                {
                    var xa = AddrOf(m, x, st, addrs);
                    if (!s_noLocalKeys && xa is { } kx) lostKnown = Pool.Join(lostKnown, kx);
                    acc = JoinAddr(acc, xa);
                    if (acc == null && s_noLocalKeys) break;
                }
                if (acc == null && !lostKnown.IsEmpty && _curState != null) _lostAddrs.Add(lostKnown);
                r = acc;
                break;
            }
            default: r = null; break;
        }
        addrs[a.Id] = r;
        _addrCollect.RemoveAt(_addrCollect.Count - 1);
        _addrDeps[a.Id] = mine;
        if (_addrCollect.Count > 0) _addrCollect[^1].AddRange(mine);
        return r;
    }

    // (the address sets a phi lost to an unknown address while a method was evaluated: escaped after its sinks)

    /// <summary>The join of address sets (no cap: keys are few).</summary>
    IdSet? JoinAddr(IdSet? a, IdSet? b) => a is { } x && b is { } y ? Pool.Join(x, y) : null;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void WriteAddr(State st, Var v, IdSet? add, Action<MethodDesc> enqueue)
    {
        if (t_fx is { } fx)
        {
            if (st.Ids.TryGetValue(v, out int wid) && st.Sets[wid] is { } cur && add is { } a && a.IsSubsetOf(cur)) return;
            fx.Ops.Add(new FxOp(FxKind.WriteAddr, v, add, false, 0));
            return;
        }
        int id = VarId(st, v);
        var old = st.Sets[id];
        // (into a parameter or a result whose addresses are unknown: what it gets goes where the solve cannot follow)
        if (old == null) { EscapeKeys(st, add, enqueue); return; }
        if (s_topRoots) _capped = false;
        var nw = JoinKeys(old, add);
        if (nw is { } ns && old is { } os && ns.Equals(os)) return;
        // (with the per-local keys: the addresses it held so far go where the solve cannot follow now, as an unknown
        // parameter's or result's do)
        if (nw == null && !s_noLocalKeys) EscapeKeys(st, old, enqueue);
        if (s_topRoots && nw == null && !_varTop.ContainsKey(id)) _varTop[id] = NewCause("addr-unknown", st.Vars[id].ToString() + " by " + CurOp + " " + CurX + " of " + (!_curNode.IsNull && _curNode.ArgCount > 0 ? _curNode.A[0].Op + " " + _curNode.A[0].X + (_curNode.A[0].ArgCount > 0 ? " <- " + _curNode.A[0].A[0].Op + " " + _curNode.A[0].A[0].X : "") : "") + " in " + _curMethod);
        st.Sets[id] = nw;
        if (st.Vars[id].Kind == VarKind.Key && st.Vars[id].Key.ToString() == "Elem T object") Console.Error.WriteLine("PROBE write " + id + " = " + (nw is { } pw ? string.Join(",", pw.Items.ToArray().Select(PseudoName)) : "top") + " in " + _curMethod);
        Notify(st, id, enqueue);
    }

    /// <summary>A variable grew: its readers run again, from the nodes that read it.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Notify(State st, int id, Action<MethodDesc> enqueue)
    {
        // (a reader with a variable changed already is queued: a method's Changed is emptied only when it runs)
        if (InRoundEval) throw new SerialOnly();
        foreach (var rs in st.Readers[id])
            if (rs.Changed.Add(id) && rs.Changed.Count == 1) enqueue(rs.Method);
    }

    /// <summary>A read through a reference: the keys it may point at (unknown for a frame variable), or the slots of
    /// its type when its address set is unknown.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? ReadThrough(MethodDesc m, FNode addr, TypeDesc? staticType, State st, Dictionary<int, IdSet?> addrs)
    {
        if (AddrOf(m, addr, st, addrs) is { } keys)
        {
            IdSet? acc = IdSet.Empty;
            foreach (int k in keys.Items) { if (k == LocalKey) return null; acc = Join(acc, !s_noLocalKeys && IsLocalVarKey(Keys[k]) ? ReadLocal(st, k, (addr.Type as ByRefType)?.ParameterType, staticType, m) : ReadKey(st, Keys[k], staticType, m)); if (acc == null) break; }
            return acc;
        }
        return addr.Type is ByRefType br ? ReadKey(st, MemKey.Slot(br.ParameterType), staticType, m) : null;
    }

    /// <summary>A solved address set Groups may place a store on: known and not empty, every key a
    /// field or an element key whose address never escaped (no Slot, no static, no frame or per-local key).</summary>
    bool SolvedQualifies(State st, IdSet keys)
    {
        bool any = false;
        foreach (int k in keys.Items)
        {
            if (k == LocalKey) return false;
            var key = Keys[k];
            if (key.Kind is not (KeyKind.Field or KeyKind.Elem)) return false;
            // (a field of a struct lives inside its containers (an [InlineArray]'s declared field: Unsafe.Add over Node.Slots' Four.E,
            // c208), whose slot hubs only the unplaced store closes (Groups.LeafWrittenThrough))
            if (key.Kind == KeyKind.Field && key.Target is FieldDesc { OwningType.IsValueType: true }) return false;
            if (st.Escaped.Contains(VarId(st, new Var(VarKind.Key, null, 0, key)))) return false;
            any = true;
        }
        return any;
    }

    /// <summary>After the solve, once: the solve-placed candidates whose set doesn't qualify are unplaced after all.</summary>
    void SettleSolvedPlacement(State st)
    {
        if (st.SolvedSettled) return;
        st.SolvedSettled = true;
        foreach (var (_, keys) in st.SolvedThrough)
            if (!SolvedQualifies(st, keys))
                foreach (int k in keys.Items) if (k != LocalKey) st.UnplacedWrittenThrough.Add(VarId(st, new Var(VarKind.Key, null, 0, Keys[k])));
    }

    /// <summary>The keys a store through this address (of unknown origin) writes, when the solve places it (Groups puts it
    /// on their hubs); null when it is unplaced.</summary>
    internal List<MemKey>? SolvedAddressKeys(MethodDesc m, int addrId)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        SettleSolvedPlacement(st);
        if (!st.SolvedThrough.TryGetValue((m, addrId), out var keys) || !SolvedQualifies(st, keys)) return null;
        var l = new List<MemKey>();
        foreach (int k in keys.Items) l.Add(Keys[k]);
        return l;
    }

    /// <summary>A store of a reference through an address wrote key variable id (placed: through a parameter address sites
    /// place, whose stores the callers' hubs take).</summary>
    void WrittenThroughVar(State st, Var v, bool placed)
    {
        if (t_fx is { } fx) fx.Ops.Add(new FxOp(FxKind.WrittenThrough, v, null, placed, 0));
        else AddWrittenThrough(st, VarId(st, v), placed);
    }

    static void AddWrittenThrough(State st, int id, bool placed)
    {
        st.WrittenThrough.Add(id);
        if (!placed) st.UnplacedWrittenThrough.Add(id);
    }

    /// <summary>A store through a reference.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void WriteThrough(MethodDesc m, FNode addr, FNode value, State st, Dictionary<int, IdSet?> addrs, Func<FNode, IdSet?> of, Action<MethodDesc> enqueue)
    {
        if (value.Kind != VK.Ref) return;
        if (AddrOf(m, addr, st, addrs) is { } keys)
        {
            // (address sites: a store through a placed parameter is its callers' store, which Groups closes or links
            // at the store through their hubs; its keys are written as always, and written through, but not unplaced)
            var cls = ClassifyAddress(addr);
            bool placed = cls.Kind == AddrKind.Param && AddressSiteOf(m, (int)cls.At.I).Placed;
            // (an address of unknown origin whose solved set Groups can place: not unplaced until SettleSolvedPlacement says
            // the final set doesn't qualify)
            if (!placed && cls.Kind == AddrKind.Unknown)
            {
                if (t_fx is { } fx) fx.Ops.Add(new FxOp(FxKind.SolvedThrough, default, keys, false, addr.Id));
                else st.SolvedThrough[(m, addr.Id)] = keys;
                placed = true;
            }
            foreach (int k in keys.Items) if (k != LocalKey) { Write(st, new Var(VarKind.Key, null, 0, Keys[k]), of(value), enqueue); WrittenThroughVar(st, new Var(VarKind.Key, null, 0, Keys[k]), placed); }
            return;
        }
        // (a method's [RawStores] contract, the trust boundary: "frame", a caller's frame variable whose address it was
        // handed, which the type sets read as unknown already; "elements", an array's element.)
        var into = RawStoresOf(m);
        if (into == "frame" && !s_noLocalKeys) { Write(st, new Var(VarKind.Key, null, 0, Keys[FrameKey]), of(value), enqueue); return; }
        if (into is "frame" or "modeled") return;
        if (s_slotsTrace && addr.Type is ByRefType sb && of(value) == null) Console.Error.WriteLine($"typesets: unknown into {(into == "elements" ? "Elem" : "Slot")} {sb.ParameterType} from {m} (address {addr.Op} {addr.X})");
        if (addr.Type is ByRefType br) { var wk = new Var(VarKind.Key, null, 0, into == "elements" ? MemKey.Elem(br.ParameterType) : MemKey.Slot(br.ParameterType)); Write(st, wk, of(value), enqueue); WrittenThroughVar(st, wk, false); }
        // (a raw pointer: RawRefStore made every slot unknown)
    }

    readonly Dictionary<MethodDesc, string?> _rawStores = new();

    /// <summary>A method's [Il2Native.Runtime.RawStores] contract ("elements", "frame"), or null..</summary>
    string? RawStoresOf(MethodDesc m)
    {
        if (_rawStores.TryGet(m, out var r)) return r;
        r = m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod em && Internal.TypeSystem.Ecma.MetadataExtensions.GetDecodedCustomAttribute(em, "Il2Native.Runtime", "RawStoresAttribute") is { } a
            && a.FixedArguments.Length == 1 && a.FixedArguments[0].Value is string into && into is "elements" or "frame" or "modeled" ? into : null;
        // (dotnet/runtime's MethodBaseInvoker.CheckArguments, not a file of this repository: its span copyOfParameters is
        // over a local, a stack-allocated struct or stackalloc memory in every caller, never a field)
        if (r == null && m.GetName() == "CheckArguments" && m.OwningType is MetadataType mbi && mbi.GetName() == "MethodBaseInvoker" && mbi.GetNamespace() == "System.Reflection") r = "elements";
        return _rawStores.Put(m, r);
    }

    /// <summary>A method's values between its evaluations, by Node.Id: they only grow, so a later evaluation
    /// recomputes only the nodes that read a variable that grew, and what uses them.</summary>
    sealed class MethodState
    {
        /// <summary>A reference value's slot (1-based, 0: none) in Local, Has and UserStart, by Node.Id.</summary>
        public int[] Dense = [];
        public IdSet?[] Local = [];
        public bool[] Has = [];
        /// <summary>A value whose Local is unknown is LeafTop (Memory/LeafTop.cs), by the same slot. // leaf-top: the kind's bit</summary>
        public bool[] Leaf = [];
        public Dictionary<int, MethodDesc[]>? Targets;
        /// <summary>A value's users: its operands' users, and a stored variable's loads for the value stored.</summary>
        public FNode[] Users = [];
        public int[] UserStart = [];
        /// <summary>The nodes (ids) that read each solve variable.</summary>
        public readonly Dictionary<int, List<FNode>> Reads = new();
        public readonly Dictionary<int, List<FNode>> SlotStores = new();
        public readonly HashSet<int> Taken = [];
        public List<FBlock> Blocks = [];
        public readonly HashSet<int> Changed = [];
        public MethodSummary? Summary;
        public HashSet<MethodDesc>? Intrinsics;
        public MethodDesc Method = null!;
        public FBody Body = null!;
        /// <summary>Evaluated once; Full: the next evaluation is of the whole body (a round's evaluation of it failed).</summary>
        public bool Evaluated, Full;

        /// <summary>A method's state before its first evaluation: its reachable blocks, its reference values' slots and their users
        /// (the body and its summary alone).</summary>
        public static MethodState Of(MethodDesc m, FBody body, MethodSummary? su)
        {
            int count = body.ValueCount + 1;
            var ms = new MethodState
            {
                Dense = new int[count], Summary = su, Method = m, Body = body, Intrinsics = su is { Intrinsics.Count: > 8 } isu ? [.. isu.Intrinsics] : null,
            };
            foreach (var bl in body.Blocks) foreach (var n in bl.Code) if (n.Op == Opc.LocA) ms.Taken.Add((int)n.I);
            ms.Blocks = Reachable(body);
            // the users of each reference value (only those change): its operands' users, and for a value stored into a
            // variable that variable's loads; counted, then laid out by value (UserStart[id] .. UserStart[id + 1])
            Dictionary<int, List<FNode>>? varLds = null;
            var dense = ms.Dense;
            int nRef = 0;
            foreach (var bl in ms.Blocks)
            {
                foreach (var n in bl.Phis) if (n.Kind == VK.Ref) dense[n.Id] = ++nRef;
                foreach (var n in bl.Code) if (n.Kind == VK.Ref) dense[n.Id] = ++nRef;
            }
            ms.Local = new IdSet?[nRef];
            ms.Has = new bool[nRef];
            ms.Leaf = new bool[nRef];   // leaf-top: one bit per value
            var start = ms.UserStart = new int[nRef + 1];
            // (a value of a block that cannot run never changes: its users are not kept)
            void Count(FNode n)
            {
                foreach (var x in n.A) if (x.Kind == VK.Ref && dense[x.Id] > 0) start[dense[x.Id]]++;
                if (n.Op == Opc.VarSt && n.ArgCount > 0 && n.A[0].Kind == VK.Ref) { if (!ms.SlotStores.TryGetValue((int)n.I, out var l)) ms.SlotStores[(int)n.I] = l = []; l.Add(n.A[0]); }
                if (n.Op == Opc.VarLd) { varLds ??= new(); if (!varLds.TryGetValue((int)n.I, out var l)) varLds[(int)n.I] = l = []; l.Add(n); }
            }
            foreach (var bl in ms.Blocks) { foreach (var n in bl.Phis) Count(n); foreach (var n in bl.Code) Count(n); }
            if (varLds != null)
                foreach (var (slot, stores) in ms.SlotStores)
                    if (varLds.TryGetValue(slot, out var lds))
                        foreach (var v in stores) if (dense[v.Id] > 0) start[dense[v.Id]] += lds.Count;
            for (int i = 1; i <= nRef; i++) start[i] += start[i - 1];
            var users = ms.Users = new FNode[start[nRef]];
            var fill = new int[nRef];
            void Fill(FNode n) { foreach (var x in n.A) if (x.Kind == VK.Ref && dense[x.Id] is > 0 and var d) users[start[d - 1] + fill[d - 1]++] = n; }
            foreach (var bl in ms.Blocks) { foreach (var n in bl.Phis) Fill(n); foreach (var n in bl.Code) Fill(n); }
            if (varLds != null)
                foreach (var (slot, stores) in ms.SlotStores)
                    if (varLds.TryGetValue(slot, out var lds))
                        foreach (var v in stores) if (dense[v.Id] is > 0 and var d) foreach (var ld in lds) users[start[d - 1] + fill[d - 1]++] = ld;
            return ms;
        }
    }

    readonly Dictionary<MethodDesc, MethodState> _methodStates = new();
    readonly Dictionary<MethodDesc, MethodState> _prebuilt = new();
    // (an evaluation's scratch, kept between them on its thread: each worker of the rounds has its own. The flags are cleared as they
    // are used; an evaluation that failed lets its thread's scratch go)
    sealed class EvalScratch
    {
        public readonly Dictionary<int, IdSet?> Addrs = new();
        public readonly Queue<FNode> Work = new();
        public readonly List<FNode> Sinks = [];
        public bool[] Queued = [], IsSink = [];
        public MethodState? CurState;
        public MethodDesc? CurMethod;
        public FNode CurNode;
        // (the variables each memoised address read, and the addresses being worked out)
        public readonly Dictionary<int, List<int>> AddrDeps = new();
        public readonly List<List<int>> AddrCollect = [];
        // (the address sets a phi lost to an unknown address while a method was evaluated: escaped after its sinks)
        public readonly List<IdSet> LostAddrs = [];
        /// <summary>A round's evaluation runs on this thread (phase A): its changes of the shared state are kept here.</summary>
        public Effects? Fx;
    }
    [ThreadStatic] static EvalScratch? t_scratch;
    static EvalScratch Scr => t_scratch ??= new();
    static Dictionary<int, IdSet?> _addrs => Scr.Addrs;
    static Queue<FNode> _work => Scr.Work;
    static List<FNode> _sinks => Scr.Sinks;
    static bool[] _queued { get => Scr.Queued; set => Scr.Queued = value; }
    static bool[] _isSink { get => Scr.IsSink; set => Scr.IsSink = value; }
    static MethodState? _curState { get => Scr.CurState; set => Scr.CurState = value; }
    static MethodDesc? _curMethod { get => Scr.CurMethod; set => Scr.CurMethod = value; }
    static FNode _curNode { get => Scr.CurNode; set => Scr.CurNode = value; }
    static Dictionary<int, List<int>> _addrDeps => Scr.AddrDeps;
    static List<List<int>> _addrCollect => Scr.AddrCollect;
    static List<IdSet> _lostAddrs => Scr.LostAddrs;
    /// <summary>The round's evaluation on this thread keeps its changes (null: they are made in place).</summary>
    static Effects? t_fx => t_scratch?.Fx;
    /// <summary>A round's evaluation runs on this thread: no new key, pseudo-type, local key or address site may be made here (the
    /// evaluation is then made again on the compile thread, SerialOnly).</summary>
    internal static bool InRoundEval => t_noNewShared || t_scratch?.Fx != null;
    [ThreadStatic] static bool t_noNewShared;
    /// <summary>Work on this thread may make no shared key, variable or memo entry outside its layer (it throws SerialOnly instead).</summary>
    internal static bool NoNewShared { get => t_noNewShared; set => t_noNewShared = value; }
    long _tBuild, _tLoop, _tSinks, _nValue, _nTargets, _nVisits, _nSinks, _nIds;
    object? CurOp => _curNode.IsNull ? null : _curNode.Op;
    object? CurX => _curNode.IsNull ? null : _curNode.X;
    static readonly bool s_slotsTrace = s_typeSetsTrace && Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_SLOTS") == "1";
    static readonly string? s_bodyDump = s_typeSetsTrace && Environment.GetEnvironmentVariable("IL2NATIVE_TYPESETS_DUMP") is { Length: > 0 } d ? d : null;

    /// <summary>The call of cm in m is one of m's intrinsics (by the method state's set while m is evaluated).</summary>
    bool IsIntrinsic(MethodDesc m, MethodDesc cm)
    {
        if (_curState is { } cs && _curMethod == m) return cs.Intrinsics?.Contains(cm) ?? cs.Summary?.Intrinsics.Contains(cm) ?? false;
        return Summary(m)?.Intrinsics.Contains(cm) ?? false;
    }

    /// <summary>The state of a method that reads a variable (the one being evaluated).</summary>
    MethodState ReaderState(MethodDesc reader) => _curState is { } cs && _curMethod == reader ? cs : _methodStates[reader];

    /// <summary>Notes that the node being computed read a variable (it runs again when the variable grows).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void NoteRead(int id)
    {
        if (_curState == null || _curNode.IsNull) return;
        if (_addrCollect.Count > 0) _addrCollect[^1].Add(id);
        if (!_curState.Reads.TryGetValue(id, out var l)) _curState.Reads[id] = l = [];
        // (a node reading the variable again in a row is noted once; one run again later may be noted twice, which
        // costs a push the queue drops)
        if (l.Count == 0 || l[^1] != _curNode) l.Add(_curNode);
    }

    /// <summary>One method's values, to their local fixed point, and what they flow into: the whole body the first time,
    /// then only the nodes that read a variable that grew, what uses their values, and the sinks among them.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Evaluate(MethodDesc m, FBody body, State st, Action<MethodDesc> enqueue)
    {
        _methodStates.TryGetValue(m, out var ms);
        // (the whole body the first time, or after an evaluation of a round failed: Full)
        bool first = ms == null || !ms.Evaluated || ms.Full;
        long tq0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int count = body.ValueCount + 1;
        _nIds += count;
        if (ms == null) ms = _methodStates[m] = _prebuilt.Remove(m, out var pre) ? pre : MethodState.Of(m, body, Summary(m));
        ms.Evaluated = true; ms.Full = false;
        _tBuild += System.Diagnostics.Stopwatch.GetTimestamp() - tq0;
        var local = ms!.Local;
        var has = ms.Has;
        var dn = ms.Dense;
        var addrs = _addrs;
        addrs.Clear();
        _addrDeps.Clear();
        IdSet? Of(FNode v) => v.Op == Opc.LdNull ? IdSet.Empty : v.Id < dn.Length && dn[v.Id] is > 0 and var d && has[d - 1] ? local[d - 1] : IdSet.Empty;
        Func<FNode, IdSet?> of = Of;
        _curState = ms; _curMethod = m;
        var work = _work;
        if (_queued.Length < count) { _queued = new bool[count * 2]; _isSink = new bool[count * 2]; }
        var queued = _queued;
        var isSink = _isSink;
        var sinks = _sinks;
        sinks.Clear();
        // (only a reference value or a virtual call computes anything here, and only a store, a return, an allocation or a
        // call flows into a variable: the others are neither run nor sunk)
        void Push(FNode n) { if (!queued[n.Id] && (n.Kind == VK.Ref || n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct)) { queued[n.Id] = true; work.Enqueue(n); } }
        void Sink(FNode n) { if (!isSink[n.Id] && (n.Op is Opc.StFld or Opc.StSFld or Opc.StElem or Opc.StInd or Opc.Ret or Opc.NewObj or Opc.Call || HasByRef(n) || !s_noLocalKeys && n.Op is Opc.VarSt or Opc.LocA && ms.Taken.Contains((int)n.I))) { isSink[n.Id] = true; sinks.Add(n); } }
        if (first)
            foreach (var bl in ms.Blocks)
            {
                foreach (var n in bl.Phis) { Push(n); Sink(n); }
                foreach (var n in bl.Code) { Push(n); Sink(n); }
            }
        else
        {
            foreach (int id in ms.Changed) if (ms.Reads.TryGetValue(id, out var ns)) foreach (var n in ns) { Push(n); Sink(n); }
        }
        ms.Changed.Clear();
        var su = ms.Summary;
        while (work.Count > 0)
        {
            var n = work.Dequeue();
            queued[n.Id] = false; _nVisits++;
            bool changed = false;
            if (n.Kind == VK.Ref)
            {
                _curNode = n;
                // (unknown: the static type's cone when it is small)
                _nValue++;
                if (s_topRoots) { _readTops.Clear(); _capped = false; }
                var v0 = Value(m, body, n, st, of, ms, addrs);
                var v = v0 ?? ConeSet(n.Type);
                if (s_topRoots)
                {
                    if (v == null)
                    {
                        var from = new List<Cause>(_readTops);
                        foreach (var a in n.A) if (a.Kind == VK.Ref && _nodeTop.TryGetValue((m, a.Id), out var ac)) from.Add(ac);
                        // (a variable's read: the values stored to it are its causes too)
                        if (n.Op == Opc.VarLd && ms.SlotStores.TryGetValue((int)n.I, out var sts)) foreach (var x in sts) if (_nodeTop.TryGetValue((m, x.Id), out var sc)) from.Add(sc);
                        _nodeTop[(m, n.Id)] = NewCause(from.Count > 0 ? "node-propagation" : _capped ? "node-cap" : "node", m + ": " + n.Op + " " + n.X + (n.Type != null ? " : " + n.Type : ""), from);
                    }
                    else _nodeTop.Remove((m, n.Id));
                }
                int di = dn[n.Id] - 1;
                if (!has[di] || !Same(local[di], v)) { local[di] = v; has[di] = true; changed = true; }
                // leaf-top: an unknown value's kind (Memory/LeafTop.cs); a change runs its users again as a set's does
                bool leaf = v == null && NodeLeaf(m, body, n, st, of, ms);
                if (ms.Leaf[di] != leaf) { ms.Leaf[di] = leaf; changed = true; }
            }
            if (n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct && n.X is MethodDesc vm && !IsIntrinsic(m, vm))
            {
                // (a virtual call's targets over its receiver's set: what reads their results and gets its arguments)
                _nTargets++;
                var t = TargetsOver(vm, n.ArgCount > 0 ? n.A[0] : default, of).ToArray();
                var ot = ms.Targets != null && ms.Targets.TryGetValue(n.Id, out var otv) ? otv : null;
                if (ot == null || !ot.SequenceEqual(t)) { (ms.Targets ??= new())[n.Id] = t; Sink(n); if (!changed && n.Kind == VK.Ref && ot != null) { Push(n); } }
            }
            if (changed) for (int k = ms.UserStart[dn[n.Id] - 1], e = ms.UserStart[dn[n.Id]]; k < e; k++) { var u = ms.Users[k]; Push(u); Sink(u); }
            if (changed) Sink(n);
        }
        _curNode = default;
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        _tLoop += ts - tq0;
        _nSinks += sinks.Count;
        foreach (var n in sinks) { _curNode = n; isSink[n.Id] = false; Sinks(m, n, st, of, enqueue, addrs); }
        _curNode = default;
        if (_lostAddrs.Count > 0) { foreach (var lost in _lostAddrs) EscapeKeys(st, lost, enqueue); _lostAddrs.Clear(); }
        _curState = null;
        _tSinks += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
        if (s_bodyDump is { } dm && m.ToString()!.Contains(dm, StringComparison.Ordinal))
        {
            Console.Error.WriteLine("typesets: body of " + m + ": " + body.Dump());
            for (int i = 0; i < count; i++)
                if (dn[i] > 0 && has[dn[i] - 1]) Console.Error.WriteLine("typesets:   v" + i + " = " + (local[dn[i] - 1] is { } x ? "{" + string.Join(", ", x.Items.ToArray().Select(t => _all![t].ToString())) + "}" : "unknown"));
        }
    }

    /// <summary>The blocks that can run: from the entry and the handlers of the tries reached, past the branches on
    /// Generics.Implements, IsNullable and IsEnum, which lowering decides from the instantiation (IlCompiler.cs) and
    /// the constant propagation does not.</summary>
    static List<FBlock> Reachable(FBody body)
    {
        var seen = new bool[body.BlockCount];
        var work = new Stack<FBlock>();
        work.Push(body.Blocks[0]);
        while (work.Count > 0)
        {
            var b = work.Pop();
            if (seen[b.Ix]) continue;
            seen[b.Ix] = true;
            foreach (var h in Ownership.ExceptionSuccs(b)) work.Push(h);
            if (b.Term is { IsNull: false, Op: Opc.BrIf } br && br.ArgCount > 0 && ConstOf(br.Arg(0)) is long c && b.Succs.Count == 2) { work.Push(c != 0 ? b.Succs[0] : b.Succs[1]); continue; }
            foreach (var x in b.Succs) work.Push(x);
        }
        // (a handler's entry, finally and fault ones too, comes in through ExceptionSuccs of its try's blocks; a
        // finally's end goes on to its leave targets, which the try's own leaves reach already)
        // (in the body's own order: the passes are faster)
        var r = new List<FBlock>();
        foreach (var b in body.Blocks) if (seen[b.Ix]) r.Add(b);
        return r;
    }

    /// <summary>An i32 the instantiation decides: Generics.IsNullable, IsEnum, Implements, constants, == and != of
    /// them; else null.</summary>
    static long? ConstOf<T>(T n) where T : IIrNode<T>
    {
        switch (n.Op)
        {
            case Opc.Const when n.Kind == VK.I32: return n.I;
            case Opc.Cmp when n.ArgCount == 2 && ConstOf(n.Arg(0)) is long a && ConstOf(n.Arg(1)) is long b:
                return (CmpOp)n.Sub switch { CmpOp.Eq => a == b ? 1 : 0, CmpOp.Ne => a != b ? 1 : 0, _ => null };
            case Opc.Call when n.X is MethodDesc m && m.OwningType is MetadataType g && g.GetName() == "Generics" && g.GetNamespace() == "Il2Native.Runtime" && m.HasInstantiation:
            {
                var t = m.Instantiation[0];
                if (t.IsCanonicalSubtype(CanonicalFormKind.Universal)) return null; // (T is known at run time only; lowering asks its descriptor)
                switch (m.GetName())
                {
                    case "IsNullable": return t.IsNullable ? 1 : 0;
                    case "IsEnum": return t.IsEnum ? 1 : 0;
                    case "Implements" when n.ArgCount > 0 && n.Arg(0).Op == Opc.LdStr && n.Arg(0).X is string name && name.LastIndexOf('.') is > 0 and var dot:
                        if (m.Context.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(name[..dot]), System.Text.Encoding.UTF8.GetBytes(name[(dot + 1)..]), throwIfNotFound: false) is not MetadataType gi) return null;
                        try { return t.CanCastTo(gi.MakeInstantiatedType(t)) ? 1 : 0; } catch (Exception) { return null; }
                }
                return null;
            }
        }
        return null;
    }

    // ---- the site heap (prototype, IL2NATIVE_SITE_HEAP=N): in the token solve, a field or element read and written through
    // objects that are all site tokens of types with at most N sites sees only those objects' own slots (and what was written
    // through an object it cannot place: the wild variable), not every object of the type. Soundness holes of the prototype: a
    // constructor's `this` starts empty (an object made without a site is not followed).
    static readonly int s_siteHeap = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_SITE_HEAP"), out int sh) ? sh : 0;
    bool _inSiteStore;

    /// <summary>The set holds only site tokens of types with at most N sites.</summary>
    bool SitePrecise(IdSet? r)
    {
        if (r is not { } set || set.IsEmpty || _tokByType == null) return false;
        foreach (int i in set.Items)
        {
            if (i < _tokN) return false;
            int ti = _tokType[i - _tokN];
            if (_tokByType[ti] is not { } l || l.Count > s_siteHeap) return false;
        }
        return true;
    }

    /// <summary>The key's own slots are all the solve knows of it: not escaped (its reads see no Slot writes), not written by raw stores,
    /// not a delegate's field.</summary>
    bool SiteKeyOk(State st, MemKey k, int uid) =>
        !st.Escaped.Contains(uid) && !st.RawRefStore && !(k.Kind == KeyKind.Field && k.Target is FieldDesc fd && fd.OwningType is MetadataType ot && IsDelegateBase(ot));

    /// <summary>What an object's slot (a field, or the elements of an array) holds, by its site token: null result: the key's own set (the
    /// token has no slots of its own).</summary>
    internal bool TokSlotHolds(int tok, MemKey k, out IdSet? set)
    {
        if (CloneSlotHolds(tok, k, out set)) return true;
        if (s_siteHeap <= 0 || !SiteTokensSolved || !SiteKeyWorthy(k)) return false;
        // (asked by the groups' solve and the handoff proof (ThreadEscape.Freeze), before the jobs: it makes variables in the token state)
        using var _ = new TokScope(this);
        if (_ts is not { } st || tok < _tokN || !SitePrecise(Pool.Of(tok))) return false;
        int uid = VarId(st, new Var(VarKind.Key, null, 0, k));
        if (!SiteKeyOk(st, k, uid)) return false;
        set = Join(st.Sets[VarId(st, new Var(VarKind.Site, null, tok, k))], st.Sets[VarId(st, new Var(VarKind.Site, null, -1, k))]);
        return true;
    }

    internal static bool SiteHeapOn => s_siteHeap > 0;

    /// <summary>A key that gets slots of its own per site: an imprecise one, a field or an element declared object, an interface or an abstract
    /// class (what it holds is not told by its type). The others keep the one shared key (the prototype gave every key slots and ran out
    /// of memory on the self-compile). IL2NATIVE_SITE_ALL_KEYS=1: all, as the prototype did.</summary>
    static readonly bool s_siteAllKeys = Environment.GetEnvironmentVariable("IL2NATIVE_SITE_ALL_KEYS") == "1";
    static bool SiteKeyWorthy(MemKey k)
    {
        if (s_siteAllKeys) return true;
        TypeDesc? t = k.Kind == KeyKind.Field && k.Target is FieldDesc fd ? fd.FieldType : k.Kind == KeyKind.Elem ? k.Target as TypeDesc : null;
        return t != null && !t.IsValueType && (t.IsObject || t.IsInterface || t is MetadataType { IsAbstract: true });
    }

    void WriteSite(State st, MemKey k, int token, IdSet? add, Action<MethodDesc> enqueue)
    {
        bool was = _inSiteStore;
        _inSiteStore = true;
        try { Write(st, new Var(VarKind.Site, null, token, k), add, enqueue); }
        finally { _inSiteStore = was; }
    }

    /// <summary>A read through a receiver of site tokens: those tokens' slots and the wild writes; null: not precise (the key's set).</summary>
    sealed class SiteRead { public IdSet? Value; }
    readonly SiteRead _siteRead = new();

    SiteRead? ReadSite(State st, MemKey k, FNode recv, Func<FNode, IdSet?> of, MethodDesc reader)
    {
        if (!_tokMode || s_siteHeap <= 0 || recv.IsNull || recv.Kind != VK.Ref || !SiteKeyWorthy(k)) return null;
        var r = of(recv);
        if (!SitePrecise(r)) return null;
        int uid = VarId(st, new Var(VarKind.Key, null, 0, k));
        if (!SiteKeyOk(st, k, uid)) { st.Readers[uid].Add(ReaderState(reader)); return null; }
        st.Readers[uid].Add(ReaderState(reader));
        IdSet? acc = st.Sets[VarId(st, new Var(VarKind.Site, null, -1, k))];
        foreach (int t in r!.Value.Items)
        {
            int sid = VarId(st, new Var(VarKind.Site, null, t, k));
            st.Readers[sid].Add(ReaderState(reader));
            acc = Join(acc, st.Sets[sid]);
            if (acc == null) break;
        }
        st.Readers[VarId(st, new Var(VarKind.Site, null, -1, k))].Add(ReaderState(reader));
        _siteRead.Value = acc;
        return _siteRead;
    }

    readonly Dictionary<MethodDesc, int[]?> _passThrough = new();

    /// <summary>The parameters a method may return as they came in (the leaves of its Ret operands that are Arg nodes, through phis),
    /// or null: none, or the method is not analyzed (a call's result is then the method's return set). The rest of what it returns is
    /// its RetOther variable (Ret, index 1). A call's result is the actual arguments' sets for these parameters (this call's, not every
    /// caller's) and what the method returns of its own: the one-call-site context where the result is a
    /// parameter.</summary>
    int[]? PassThrough(MethodDesc m)
    {
        if (_passThrough.TryGetValue(m, out var r)) return r;
        if (!Covers(m)) return null;
        JobLayer.AssertShared("TypeSets.PassThrough"); // (the solve's flow, the leaf tops and the clones': never in a job)
        return _passThrough[m] = PassThrough0(m);
    }

    /// <summary>PassThrough made (the body alone).</summary>
    int[]? PassThrough0(MethodDesc m)
    {
        int[]? r = null;
        if (Covers(m) && FlatBody(m) is { } body)
        {
            var ps = new SortedSet<int>();
            bool refs = false;
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.Ret && n.ArgCount > 0 && n.Arg(0).Kind == VK.Ref)
                    {
                        refs = true;
                        CollectArgs(n.Arg(0), ps, new bool[body.NodeCount]);
                    }
            if (refs && ps.Count > 0) r = [.. ps];
        }
        return r;
    }

    static void CollectArgs(FNode v, SortedSet<int> ps, bool[] seen)
    {
        if (seen[v.Ix]) return;
        seen[v.Ix] = true;
        if (v.Op == Opc.Arg && v.Kind == VK.Ref) ps.Add((int)v.I);
        else if (v.Op == Opc.Phi) foreach (var a in v.A) CollectArgs(a, ps, seen);
    }

    /// <summary>The leaves of a returned value that are not parameters (through phis): what the method returns of its own.</summary>
    static IEnumerable<FNode> OtherLeaves(FNode v)
    {
        var seen = new HashSet<FNode>();
        var stack = new Stack<FNode>();
        stack.Push(v);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!seen.Add(x)) continue;
            if (x.Op == Opc.Arg && x.Kind == VK.Ref) continue;
            if (x.Op == Opc.Phi) { foreach (var a in x.A) stack.Push(a); continue; }
            yield return x;
        }
    }

    /// <summary>What a call of `target` returns at this call node: the method's own returns (RetOther) and the arguments given for the
    /// parameters it passes through, where it has a pass-through summary; else its return set.</summary>
    IdSet? CallResult(State st, MethodDesc caller, MethodDesc target, FNode call, Func<FNode, IdSet?> of)
    {
        // (a direct call of a method with fresh results, in the token solve: this call's own tokens, not the method's)
        if (CallTokens(caller, call) is { } toks && (call.X == target || call.Op == Opc.NewObj))
        {
            var ps0 = PassThrough(target);
            if (ps0 == null || ps0.All(p => p < call.ArgCount && call.A[p].Kind == VK.Ref))
            {
                var acc0 = Join(ReadVar(st, new Var(VarKind.Ret, target, 2, default), caller), Pool.Of(toks));
                if (ps0 != null) foreach (int p in ps0) { acc0 = Join(acc0, of(call.A[p])); if (acc0 == null) break; }
                return acc0;
            }
        }
        if (PassThrough(target) is { } ps && ps.All(p => p < call.ArgCount && call.A[p].Kind == VK.Ref))
        {
            var acc = ReadVar(st, new Var(VarKind.Ret, target, 1, default), caller);
            foreach (int p in ps) { acc = Join(acc, of(call.A[p])); if (acc == null) break; }
            return acc;
        }
        return ReadVar(st, new Var(VarKind.Ret, target, 0, default), caller);
    }

    static bool Same(IdSet? a, IdSet? b) => a is { } x ? b is { } y && x.Equals(y) : b == null;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] IdSet? Value(MethodDesc m, FBody body, FNode n, State st, Func<FNode, IdSet?> of, MethodState ms, Dictionary<int, IdSet?> addrs)
    {
        switch (n.Op)
        {
            case Opc.LdNull: return IdSet.Empty;
            case Opc.LdStr: return _tokMode && LiteralToken(n) is int lt ? Pool.Of(lt) : Exact(n.Type);
            // (a type object is CoreLib's RuntimeType for the type)
            case Opc.TypeOf: return Exact(_all![0].Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false));
            case Opc.NewArr: return _tokMode && SiteToken(m, n) is int at0 ? Pool.Of(at0) : Exact(n.Type);
            case Opc.Box: return _tokMode && SiteToken(m, n) is int bt0 ? Pool.Of(bt0) : Exact(n.X as TypeDesc ?? n.Type);
            // (string's constructors are static factories that return the string: what they return, not any string)
            case Opc.NewObj when n.X is MethodDesc sctor && _host.ConstructorTarget(sctor) is { } stgt && stgt != sctor && !stgt.OwningType.IsValueType && stgt.Signature.ReturnType.IsString:
                return CallResult(st, m, stgt, n, of);
            case Opc.NewObj when n.X is MethodDesc ctor: return _tokMode && SiteToken(m, n) is int nt0 ? Pool.Of(nt0) : DelegateCreated(n, of) ?? Exact(ctor.OwningType);
            // (as its static type admits, as a key's read is: a parameter of type char[] holds no Array[] whatever the
            // callers' sets say, Unsafe.As's results among them)
            case Opc.Arg: return Filter(ReadVar(st, new Var(VarKind.Param, m, (int)n.I, default), m), n.Type);
            case Opc.Phi:
            {
                IdSet? acc = IdSet.Empty;
                foreach (var a in n.A) { acc = Join(acc, of(a)); if (acc == null) break; }
                return acc;
            }
            case Opc.VarLd:
            {
                int slot = (int)n.I;
                // (a variable whose address is taken, or a parameter's own storage: unknown)
                bool taken = ms.Taken.Contains(slot);
                if (taken && s_noLocalKeys || body.Var(slot).ArgIndex >= 0) return null;
                IdSet? acc = IdSet.Empty;
                if (ms.SlotStores.TryGetValue(slot, out var stores)) foreach (var x in stores) { acc = Join(acc, of(x)); if (acc == null) break; }
                if (taken && acc != null) { var vt = body.Var(slot).Type; acc = Join(acc, ReadLocal(st, LocalVarKey(m, slot, vt), vt, n.Type, m)); }
                return acc;
            }
            case Opc.CastClass or Opc.IsInst when n.X is TypeDesc ct: return Filter(of(n.A[0]), ct);
            case Opc.LdFld when n.X is FieldDesc f && !_tokMode && n.ArgCount > 0 && n.A[0].Kind == VK.Ref && InitPatternField(f) && of(n.A[0]) is { } recvSet:
                return ReadHolders(st, f, recvSet, n.Type, m);
            case Opc.LdFld when n.X is FieldDesc f:
            {
                var fieldRead = ReadSite(st, FKey(f), n.ArgCount > 0 ? n.A[0] : default, of, m) is { } sr ? Filter(sr.Value, n.Type) : ReadKey(st, FKey(f), n.Type, m);
                // (a field read through an address a reinterpreting call made, `Unsafe.As<T, VolatileObject>(ref location).Value`: the field named is the helper's, the memory
                // is the ref's, so what is read is also what the location it names holds, the stores' own provenance)
                if (fieldRead != null && n.ArgCount > 0 && n.A[0].Kind != VK.Ref && n.Kind == VK.Ref)
                    foreach (var pk in MethodSummary.Provenance(n.A[0]))
                    {
                        fieldRead = Join(fieldRead, ReadKey(st, pk, n.Type, m));
                        if (fieldRead == null) break;
                    }
                // (and what the ref itself is the address of, through the callers when it is a parameter: Volatile.Read<T>(ref location)'s
                // `Unsafe.As<T, VolatileObject>(ref location).Value` reads what each caller's location holds (Console.s_out's writer), which the
                // provenance above, a Slot, does not hold. Without it the read was only what other instantiations stored in VolatileObject.Value,
                // a RuntimeType, and the writer's counts were elided as an immortal instance's)
                if (fieldRead != null && n.Kind == VK.Ref && n.ArgCount > 0 && n.A[0].Kind != VK.Ref
                    && n.A[0] is { Op: Opc.Call, X: MethodDesc rm } && MethodSummary.IsReinterpret(rm))
                    fieldRead = Join(fieldRead, ReadThrough(m, n.A[0], n.Type, st, addrs));
                return fieldRead;
            }
            case Opc.LdSFld when n.X is FieldDesc sf: return ReadKey(st, FKey(sf), n.Type, m);
            // (a record's field-writing thunk reads the value it stores from args[0]: SetValueInternal's value, Memory/ReflectWrites.cs)
            case Opc.LdElem when n.ArgCount > 1 && n.A[0].Op == Opc.Arg && n.A[0].I == 1 && ConstOf(n.A[1]) == 0 && FieldThunkValue(m) is { } tv: return Filter(ReadVar(st, new Var(VarKind.Param, tv.Method, tv.Param, default), m), n.Type);
            case Opc.LdElem when n.ArgCount > 0 && n.A[0].Type is ArrayType at: return CloneRead(st, MemKey.Elem(at.ElementType), n.A[0], of, m) is { } cer ? Filter(cer.Value, n.Type) : ReadSite(st, MemKey.Elem(at.ElementType), n.A[0], of, m) is { } er ? Filter(er.Value, n.Type) : ReadElemsOf(st, MemKey.Elem(at.ElementType), n.A[0].Kind == VK.Ref ? of(n.A[0]) : null, n.Type, m);
            case Opc.LdInd or Opc.LdObj when n.ArgCount > 0: return ReadThrough(m, n.A[0], n.Type, st, addrs);
            // (a string.FastAllocateString call in the token solve: its site's token)
            case Opc.Call when _tokMode && SiteToken(m, n) is int st0 && n.X is MethodDesc sfa && IsTakeOfNewString(n): return Pool.Of(st0);
            case Opc.Call when n.X is MethodDesc cm:
            {
                // (Interlocked.Exchange/CompareExchange and Volatile.Read of a reference, whatever their IL does with
                // addresses: the slot's value)
                if (RefSlotApi(cm) is "exchange" or "read" && n.ArgCount > 0 && IsRef(n.A[0])) return ReadThrough(m, n.A[0], n.Type, st, addrs);
                if (ArraysApi(cm) == "get" && n.ArgCount > 0 && !InCopySlow(m)) return BoxedElements(st, of(n.A[0]), m);
                if (ReflectionInvokeResult(cm, n) is { } rr) return rr;
                if (!_tokMode && IsBorrowObject(cm) && ReflectBorrow(st, m) is { } rb) return rb.Set;
                var su = Summary(m);
                if (IsIntrinsic(m, cm))
                {
                    if (MethodSummary.NewByName(cm, n) is { } made) return Exact(made.OwningType);
                    if (MethodSummary.NewTraps(cm, n)) return IdSet.Empty;
                    if (cm.GetName() == "As" && cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe" && n.ArgCount == 1) return of(n.A[0]);
                    // (Interlocked.Exchange / CompareExchange of a reference: the slot's old value)
                    if (IntrinsicSignatures.WritesThroughFirstRef(cm) && n.ArgCount > 0) return ReadThrough(m, n.A[0], n.Type, st, addrs);
                    return null;
                }
                // (a delegate's Invoke: what the methods its exact types were made over return; Top for a type made in a way the creation sites do not show)
                if (!_dlgDynamic && cm.OwningType.IsDelegate && Il2Native.IL.Lower.IlCompiler.IsDelegateInvoke(cm) && n.ArgCount > 0 && n.A[0].Kind == VK.Ref && Real(of(n.A[0])) is { } drs)
                {
                    IdSet? dacc = IdSet.Empty;
                    foreach (int di in drs.Items)
                    {
                        var dtyp = TypeOfId(di);
                        if (_dlgUnknown.Contains(dtyp) || !_dlgMethods.TryGetValue(dtyp, out var dms)) { dacc = null; break; }
                        foreach (var dmm in dms) { dacc = Join(dacc, ReadVar(st, new Var(VarKind.Ret, dmm, 0, default), m)); if (dacc == null) break; }
                        if (dacc == null) break;
                    }
                    if (dacc != null) return Filter(dacc, n.Type);
                }
                if ((CallKind)n.Sub == CallKind.Direct) return DelegateCombined(cm, n, of, Filter(CallResult(st, m, cm, n, of), n.Type));
                // (a virtual call: the results of the targets over the receiver's types)
                IdSet? acc = IdSet.Empty;
                foreach (var t in TargetsOver(cm, n.ArgCount > 0 ? n.A[0] : default, of)) { acc = Join(acc, CallResult(st, m, t, n, of)); if (acc == null) break; }
                return acc;
            }
            default: return null;
        }
    }


    static readonly HashSet<string> s_dbg = new();
    static bool IsBorrowObject(MethodDesc cm) => cm.HasInstantiation && cm.Instantiation.Length == 1 && cm.Instantiation[0].IsObject && cm.GetName() == "Borrow"
        && cm.OwningType is MetadataType { } rt && rt.GetName() == "Rt" && rt.GetNamespace() == "Il2Native.Runtime";

    IdSet? _valueBoxes;
    List<FieldDesc>? _structRefFields;

    /// <summary>The objects Rt.Borrow&lt;object&gt; makes of raw words where the runtime walks values it has no types for, by the walk:
    /// Meta.ArgsFrom (the arguments of a reflection call: a value as a box of any value type, a reference as the object[] it came
    /// from held it) and ValueType.DefaultEquals / GetHashCode (a reference field of a struct: what any struct's reference fields
    /// hold). Null: not one of these.</summary>
    sealed class Reflected { public IdSet? Set; }
    Reflected? ReflectBorrow(State st, MethodDesc m)
    {
        if (m.OwningType is not MetadataType { } ot) return null;
        string name = m.GetName();
        if (ot.GetName() == "Meta" && ot.GetNamespace() == "Il2Native.Runtime" && name == "ArgsFrom")
        {
            _valueBoxes ??= Pool.Of(Enumerable.Range(0, _all!.Length).Where(i => _all[i].IsValueType));
            return new Reflected { Set = Join(_valueBoxes, ReadKey(st, MemKey.Elem(_all![0].Context.GetWellKnownType(WellKnownType.Object)), null, m)) };
        }
        if (ot.GetName() == "ValueType" && ot.GetNamespace() == "System" && name is "DefaultEquals" or "GetHashCode")
        {
            if (_structRefFields == null)
            {
                var seen = new HashSet<TypeDesc>();
                var l = new List<FieldDesc>();
                void Walk(TypeDesc t)
                {
                    if (!t.IsValueType || t is not MetadataType mt || !seen.Add(t)) return;
                    foreach (var f in mt.GetFields())
                    {
                        if (f.IsStatic) continue;
                        if (f.FieldType.IsValueType) Walk(f.FieldType);
                        else if (Il2Native.IL.Ir.Kinds.Counted(f.FieldType)) l.Add(f);
                    }
                }
                foreach (var t in _all!) Walk(t);
                _structRefFields = l;
            }
            IdSet? acc = IdSet.Empty;
            foreach (var f in _structRefFields) { acc = Join(acc, ReadKey(st, FKey(f), f.FieldType, m)); if (acc == null) break; }
            return new Reflected { Set = acc };
        }
        return null;
    }

    /// <summary>Il2NativeArrays.GetBoxed / SetBoxed (Array.GetValue, SetValue and Array.Copy's slow path), whose element
    /// accesses are raw: "get", "set" or null. The type sets model them by the array types they are given, element
    /// key to element key, instead of a store of an unknown value into every reference element.</summary>
    readonly Dictionary<MethodDesc, string?> _arraysApi = new();
    string? ArraysApi(MethodDesc m)
    {
        if (_arraysApi.TryGet(m, out var r)) return r;
        r = m.OwningType is MetadataType t && t.GetName() == "Il2NativeArrays" && t.GetNamespace() == "Il2Native.Runtime" && m.Signature.IsStatic
            ? m.GetName() switch
            {
                "GetBoxed" when m.Signature.Length == 2 => "get",
                "SetBoxed" when m.Signature.Length == 3 => "set",
                // (the copy of elements between arrays that may be of different reference types: FastCopy, CopySlow)
                "FastCopy" when m.Signature.Length == 5 && m.Signature[0].ToString()!.Contains("ObjectHandleOnStack") => "copy",
                _ => null,
            }
            : null;
        return _arraysApi.Put(m, r);
    }

    /// <summary>The slow path of Array.Copy, whose GetBoxed and SetBoxed take the arrays of every call of Array.Copy: its
    /// flows are modeled at those calls instead (ArrayCopyOperands), so that a copy of Nodes to Nodes does not put Nodes
    /// into an object[] another call copies strings into.</summary>
    static bool InCopySlow(MethodDesc m) => m.GetName() == "CopySlow" && m.OwningType is MetadataType t && t.GetName() == "Array" && t.GetNamespace() == "System";

    /// <summary>The source and destination array operands of a call of Array.Copy, ConstrainedCopy or CopyTo from outside
    /// System.Array, or null.</summary>
    (FNode Src, FNode Dst)? ArrayCopyOperands(MethodDesc caller, MethodDesc cm, FNode call)
    {
        string name = cm.GetName();
        static bool IsArrayType(TypeDesc x) => x is MetadataType pt && pt.GetName() == "Array" && pt.GetNamespace() == "System";
        (FNode, FNode)? ops = null;
        if (name is "Copy" or "ConstrainedCopy" && cm.Signature.IsStatic && cm.OwningType is MetadataType t && IsArrayType(t))
        {
            int first = -1, second = -1;
            for (int i = 0; i < cm.Signature.Length && i < call.ArgCount; i++)
                if (IsArrayType(cm.Signature[i])) { if (first < 0) first = i; else if (second < 0) second = i; }
            if (first >= 0 && second >= 0) ops = (call.A[first], call.A[second]);
        }
        // (ICollection.CopyTo(Array, int) and Array.CopyTo: the receiver's elements into the argument)
        else if (name == "CopyTo" && !cm.Signature.IsStatic && cm.Signature.Length == 2 && IsArrayType(cm.Signature[0]) && call.ArgCount >= 2) ops = (call.A[0], call.A[1]);
        // (a public overload that hands its own parameters on: modeled at its callers, whose operands are exact)
        if (ops is { } o && o.Item1.Op == Opc.Arg && o.Item2.Op == Opc.Arg && caller.OwningType is MetadataType ct && IsArrayType(ct)) return null;
        return ops;
    }

    /// <summary>What GetBoxed gives from arrays of these exact types: a reference element's key, a box of a value element's
    /// type. Unknown arrays: unknown.</summary>
    IdSet? BoxedElements(State st, IdSet? arrays, MethodDesc reader)
    {
        if (Real(arrays) is not { } set) return null;
        IdSet? acc = IdSet.Empty;
        foreach (int i in set.Items)
        {
            if (TypeOfId(i) is not ArrayType at) return null;
            var e = at.ElementType;
            if (e.IsPointer || e.IsByRef || e.IsFunctionPointer) return null;
            acc = Join(acc, e.IsValueType ? Exact(e) : ReadElemsExact(st, e, reader));
            if (acc == null) return null;
        }
        return acc;
    }

    /// <summary>SetBoxed(array, pos, value): the value goes into the element key of each array type the array can be, kept to
    /// what the element admits (the store is checked at run time).</summary>
    void ModelSetBoxed(State st, IdSet? arrays, IdSet? value, Action<MethodDesc> enqueue)
    {
        void Put(TypeDesc e, IdSet? v)
        {
            var k = new Var(VarKind.Key, null, 0, MemKey.Elem(e));
            Write(st, k, Filter(v, e), enqueue);
            WrittenThroughVar(st, k, false);
        }
        if (Real(arrays) is not { } set) { Put(_all![0].Context.GetWellKnownType(WellKnownType.Object), value); return; }
        foreach (int i in set.Items)
        {
            if (TypeOfId(i) is not ArrayType at) { Put(_all[0].Context.GetWellKnownType(WellKnownType.Object), value); continue; }
            if (at.ElementType.IsValueType || at.ElementType.IsPointer || at.ElementType.IsByRef) continue;
            Put(at.ElementType, value);
        }
    }

    /// <summary>The memory keys a byref parameter of a method may point at, once the sets are solved (Var(-1): a frame
    /// variable of some caller). Null: not solved or unknown.</summary>
    internal IReadOnlyList<MemKey>? AddrParamKeys(MethodDesc m, int index)
    {
        if (!TypeSetsSolved || _ts is not { } st) return null;
        if (_externalParams!.Contains(m)) return null;
        if (!st.Ids.TryGetValue(new Var(VarKind.AddrParam, m, index, default), out int id)) return [];
        if (st.Sets[id] is not { } set) return null;
        return set.Items.ToArray().Select(k => Keys[k]).ToArray();
    }

    /// <summary>CopyElements(src, si, dst, di, n, size): the elements of the source arrays' types go into the destination arrays' element
    /// keys (kept to what each admits). Unknown arrays: any element may go into any reference array.</summary>
    void ModelCopyElements(State st, IdSet? from, IdSet? to, MethodDesc reader, Action<MethodDesc> enqueue)
    {
        var obj = _all![0].Context.GetWellKnownType(WellKnownType.Object);
        void Put(TypeDesc e, IdSet? v)
        {
            var k = new Var(VarKind.Key, null, 0, MemKey.Elem(e));
            Write(st, k, Filter(v, e), enqueue);
            WrittenThroughVar(st, k, false);
        }
        if (Real(from) is not { } src || Real(to) is not { } dst) { Put(obj, null); return; }
        // (each source's elements once, joined, then one write per destination element type: a write is a join and Filter keeps
        // item by item, so the keys end as the pairs' writes leave them; an unknown source is its own write (Filter's cone).
        // f449: the pairs were a quarter of the compile)
        IdSet? union = null; bool any = false, unknown = false;
        foreach (int i in src.Items)
        {
            if (TypeOfId(i) is not ArrayType stt) continue;
            if (stt.ElementType.IsPointer || stt.ElementType.IsByRef) continue;
            var v = stt.ElementType.IsValueType ? Exact(stt.ElementType) : ReadElemsExact(st, stt.ElementType, reader);
            if (v is not { } vs) { unknown = true; continue; }
            union = any ? Pool.Join(union!.Value, vs) : vs; any = true;
        }
        if (!any && !unknown) { foreach (int j in dst.Items) if (TypeOfId(j) is not ArrayType) { Put(obj, null); break; } return; }
        var done = new HashSet<TypeDesc>();
        bool objDone = false;
        foreach (int j in dst.Items)
        {
            if (TypeOfId(j) is not ArrayType dt) { if (!objDone) { Put(obj, null); objDone = true; } continue; }
            if (dt.ElementType.IsValueType || dt.ElementType.IsPointer || dt.ElementType.IsByRef || !done.Add(dt.ElementType)) continue;
            if (unknown) Put(dt.ElementType, null);
            if (any) Put(dt.ElementType, union);
        }
    }

    /// <summary>The memory keys the byref a method returns may point at (Var(-1): a frame variable). Null: not solved or unknown.</summary>
    internal IReadOnlyList<MemKey>? AddrRetKeys(MethodDesc m)
    {
        if (!TypeSetsSolved || _ts is not { } st || !Covers(m)) return null;
        if (!st.Ids.TryGetValue(new Var(VarKind.AddrRet, m, 0, default), out int id)) return [];
        if (st.Sets[id] is not { } set) return null;
        return set.Items.ToArray().Select(k => Keys[k]).ToArray();
    }

    /// <summary>The library's reference-slot methods: "exchange" (Interlocked.Exchange, CompareExchange: read the old
    /// value, maybe store the new one), "read" (Volatile.Read), "write" (Volatile.Write), or null.</summary>
    readonly Dictionary<MethodDesc, string?> _refSlot = new();
    string? RefSlotApi(MethodDesc m) { if (!_refSlot.TryGet(m, out var r)) r = _refSlot.Put(m, RefSlotApi0(m)); return r; }

    static string? RefSlotApi0(MethodDesc m)
    {
        if (m.OwningType is not MetadataType t || t.GetNamespace() != "System.Threading" || m.Signature.Length == 0 || m.Signature[0] is not ByRefType br || Kinds.Of(br.ParameterType) != VK.Ref) return null;
        return (t.GetName(), m.GetName()) switch
        {
            ("Interlocked", "Exchange" or "CompareExchange") => "exchange",
            ("Volatile", "Read") => "read",
            ("Volatile", "Write") => "write",
            _ => null,
        };
    }

    /// <summary>A virtual call's targets over its receiver's set (the static type's when the set is unknown).</summary>
    /// <summary>A slot's targets over the receiver's set (`of` gives it). `tokenSets`: `of` gives the token solve's sets,
    /// read after it (CloneTokens' audit): their ids past the constructed types are site tokens, not hook E's
    /// pseudo-types (the two number from the same base), so they are not mapped by Real; TypeOfId reads a token.</summary>
    IEnumerable<MethodDesc> TargetsOver(MethodDesc slot, FNode receiver, Func<FNode, IdSet?> of, bool tokenSets = false)
    {
        var rs = !receiver.IsNull && receiver.Kind == VK.Ref ? (tokenSets ? of(receiver) : Real(of(receiver))) : null;
        if (rs is not { } set) return Targets(slot, !receiver.IsNull && receiver.Kind == VK.Ref ? receiver.Type : null);
        // (a set read as the type solve's holds constructed types only once Real has mapped its pseudo-types: an id past
        // them is a site token read in the wrong mode, the c553 class)
        if (!tokenSets && !_tokMode && set.Count > 0 && set.Items[^1] >= _all!.Length)
            throw new InvalidOperationException($"type sets: TargetsOver of {slot} read a set with id {set.Items[^1]} past the {_all.Length} constructed types outside the token solve");
        if (_targetsOver.TryGet((slot, set, tokenSets), out var known)) return known;
        var r = new HashSet<MethodDesc>();
        foreach (int i in set.Items) r.UnionWith(CanonDispatch.Impls(_host, TypeOfId(i), slot));
        // (sorted by stable key, as before; the keys of distinct methods differ)
        var keyed = new List<(string K, MethodDesc M)>(r.Count);
        foreach (var x in r) keyed.Add((StableKey.Of(x), x));
        keyed.Sort((a, b) => string.CompareOrdinal(a.K, b.K));
        var sorted = new MethodDesc[keyed.Count];
        for (int i = 0; i < sorted.Length; i++) sorted[i] = keyed[i].M;
        return _targetsOver.Put((slot, set, tokenSets), sorted);
    }

    // (a slot's targets over a receiver set: the same for every call that asks; keyed by the mode the set is read in, since
    // ids past the constructed types are site tokens in the token solve's sets)
    readonly Dictionary<(MethodDesc, IdSet, bool), MethodDesc[]> _targetsOver = new();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)] void Sinks(MethodDesc m, FNode n, State st, Func<FNode, IdSet?> of, Action<MethodDesc> enqueue, Dictionary<int, IdSet?> addrs)
    {
        void Key(MemKey k, FNode v, FNode recv = default)
        {
            if (v.Kind != VK.Ref) return;
            if (_tokMode && s_siteHeap > 0 && !recv.IsNull && k.Kind is KeyKind.Field or KeyKind.Elem && SiteKeyWorthy(k))
            {
                var val = of(v);
                var r = of(recv);
                _inSiteStore = true;
                try { Write(st, new Var(VarKind.Key, null, 0, k), val, enqueue); } finally { _inSiteStore = false; }
                if (SitePrecise(r)) foreach (int t in r!.Value.Items) WriteSite(st, k, t, val, enqueue);
                else WriteSite(st, k, -1, val, enqueue);
                return;
            }
            if (CloneStore(st, m, n, k, v, recv, of, enqueue)) return;
            Write(st, new Var(VarKind.Key, null, 0, k), of(v), enqueue, v);   // leaf-top: the value moved
        }
        for (int k = 0; k < n.ArgCount; k++)
            if (IsRef(n.A[k]) && !Follows(m, n, k)) EscapeKeys(st, AddrOf(m, n.A[k], st, addrs), enqueue);
        void Args(MethodDesc target, FNode call, int skip, IdSet? self)
        {
            if (self != null || skip == 1 && call.Op == Opc.NewObj) Write(st, new Var(VarKind.Param, target, 0, default), self, enqueue);
            for (int i = 0; i < call.ArgCount; i++)
            {
                if (call.A[i].Kind == VK.Ref) { Write(st, new Var(VarKind.Param, target, i + skip, default), of(call.A[i]), enqueue, call.A[i]); }   // leaf-top: the argument moved
                else if (IsRef(call.A[i])) WriteAddr(st, new Var(VarKind.AddrParam, target, i + skip, default), AddrOf(m, call.A[i], st, addrs), enqueue);
            }
        }
        if (n.Op is Opc.Call or Opc.NewObj) DelegateParamWrites(m, n, of, enqueue, addrs);
        switch (n.Op)
        {
            // (the per-local keys: a variable whose address is taken holds, in its key, what is stored into it directly as
            // well as through its address, and a parameter's key the arguments it was called with, so that a read through
            // the address, here or in a callee, sees them all)
            case Opc.VarSt when !s_noLocalKeys && n.ArgCount > 0 && n.A[0].Kind == VK.Ref:
            {
                var vb = ReaderState(m).Body;
                int slot = (int)n.I;
                Write(st, new Var(VarKind.Key, null, 0, Keys[LocalVarKey(m, slot, vb.Var(slot).Type)]), of(n.A[0]), enqueue, n.A[0]);   // leaf-top: the value moved
                break;
            }
            case Opc.LocA when !s_noLocalKeys && ReaderState(m).Body is var pb && pb.Var((int)n.I) is { ArgIndex: >= 0 } pv && pv.Type is { } lpt && Kinds.Of(lpt) == VK.Ref:
                Write(st, new Var(VarKind.Key, null, 0, Keys[LocalVarKey(m, (int)n.I, lpt)]), ReadVar(st, new Var(VarKind.Param, m, pv.ArgIndex, default), m), enqueue);
                break;
            case Opc.StFld when n.X is FieldDesc rf && rf.FieldType is ByRefType && n.ArgCount > 1 && IsRef(n.A[1]): WriteAddr(st, new Var(VarKind.Key, null, 0, FKey(rf)), AddrOf(m, n.A[1], st, addrs), enqueue); break;
            case Opc.StFld when n.X is FieldDesc f && n.ArgCount > 1: Key(FKey(f), n.A[1], n.A[0]); WriteFieldHolders(st, m, n, of, enqueue); break;
            case Opc.StSFld when n.X is FieldDesc sf && n.ArgCount > 0: Key(FKey(sf), n.A[0]); break;
            case Opc.StElem when n.ArgCount > 2:
                Key(n.A[0].Type is ArrayType at ? MemKey.Elem(at.ElementType) : MemKey.Slot(n.A[2].Type ?? _all![0].Context.GetWellKnownType(WellKnownType.Object)), n.A[2], n.A[0].Type is ArrayType ? n.A[0] : default);
                break;
            case Opc.StInd when n.ArgCount > 1 && n.A[1].Kind == VK.Ref: WriteThrough(m, n.A[0], n.A[1], st, addrs, of, enqueue); break;
            case Opc.Ret when n.ArgCount > 0 && n.A[0].Kind == VK.Ref:
                Write(st, new Var(VarKind.Ret, m, 0, default), of(n.A[0]), enqueue, n.A[0]);   // leaf-top: the value returned
                // (a method that returns some of its parameters: what else it returns, apart from them: PassThrough)
                if (PassThrough(m) is { } pt) foreach (var leaf in OtherLeaves(n.A[0])) Write(st, new Var(VarKind.Ret, m, 1, default), of(leaf), enqueue, leaf);   // leaf-top: the value returned
                // (in the token solve, apart from the fresh allocations, whose tokens are each call's own: FreshInfo)
                if (_tokMode && FreshInfo(m) is { } fi) foreach (var leaf in OtherLeaves(n.A[0])) if (!fi.Leaves.Contains(leaf)) Write(st, new Var(VarKind.Ret, m, 2, default), of(leaf), enqueue);
                break;
            case Opc.Ret when n.ArgCount > 0 && IsRef(n.A[0]): WriteAddr(st, new Var(VarKind.AddrRet, m, 0, default), AddrOf(m, n.A[0], st, addrs), enqueue); break;
            case Opc.NewObj when n.X is MethodDesc ctor:
            {
                var target = _host.ConstructorTarget(ctor);
                // (string's constructors are static methods: the arguments shift down)
                if (target != ctor) { Args(target, n, 0, null); CloneCall(st, m, n, of, enqueue); }
                else { Args(target, n, 1, _tokMode && SiteToken(m, n) is int nt1 ? Pool.Of(nt1) : Exact(ctor.OwningType)); WriteParamStores(st, n, ctor, Exact(ctor.OwningType), -1, enqueue, of); }
                break;
            }
            case Opc.Call when n.X is MethodDesc cm:
            {
                CloneCall(st, m, n, of, enqueue);
                // (Interlocked.Exchange/CompareExchange, Volatile.Write of a reference: the value goes into the slot; the
                // callee's own IL works on raw addresses, and the slot's readers see the value from here)
                if (RefSlotApi(cm) is "exchange" or "write" && n.ArgCount > 1 && IsRef(n.A[0])) { WriteThrough(m, n.A[0], n.A[1], st, addrs, of, enqueue); break; }
                if (ArraysApi(cm) == "set" && n.ArgCount > 2 && n.A[2].Kind == VK.Ref && !InCopySlow(m)) ModelSetBoxed(st, of(n.A[0]), of(n.A[2]), enqueue);
                // (Array.Copy and CopyTo: the elements of the source arrays' types into the destination's, by what this call
                // is given. Not the calls inside System.Array itself, which pass their own parameters on, the union over all
                // callers: those the public calls model; CopyElements is raw and models nothing)
                if (ArrayCopyOperands(m, cm, n) is { } ops) ModelCopyElements(st, of(ops.Src), of(ops.Dst), m, enqueue);
                else if (ArraysApi(cm) == "copy") ModelCopyElements(st, null, null, m, enqueue);
                var su = Summary(m);
                if (IsIntrinsic(m, cm))
                {
                    if (MethodSummary.NewByName(cm, n) is { } made) Write(st, new Var(VarKind.Param, made, 0, default), Exact(made.OwningType), enqueue);
                    // (Interlocked.Exchange(ref slot, v), CompareExchange(ref slot, v, c): v may go into the slot)
                    if (IntrinsicSignatures.WritesThroughFirstRef(cm) && n.ArgCount > 1) WriteThrough(m, n.A[0], n.A[1], st, addrs, of, enqueue);
                    break;
                }
                // (Unsafe.Add, AddByteOffset, ... on a ref of a reference type whose result this site places (TypeRoots.cs SpanElementAddress):
                // the move is modelled here, its result the moved blocks' keys. Its address is not given to the callee's body, whose own
                // arithmetic sees the union of every caller's address with an offset it cannot see, and so would escape every block any caller
                // moves within, and their siblings (Span<object>.get_Item's Unsafe.Add<object> is a live method since the scan marks the
                // calls it evaluates: a span over one field escaped the fields before it)
                if (ElementArithmetic(m, cm) && SpanElementAddress(cm, n, x => AddrOf(m, x, st, addrs)) != null) break;
                var recv = n.ArgCount > 0 && n.A[0].Kind == VK.Ref ? of(n.A[0]) : null;
                if ((CallKind)n.Sub == CallKind.Direct) { Args(cm, n, 0, null); WriteParamStores(st, n, cm, recv, 0, enqueue, of); }
                else foreach (var t in TargetsOver(cm, n.ArgCount > 0 ? n.A[0] : default, of)) { Args(t, n, 0, null); WriteParamStores(st, n, t, DispatchedTo(cm, t, recv), 0, enqueue, of); }
                break;
            }
        }
    }
}
