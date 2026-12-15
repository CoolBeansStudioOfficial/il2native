#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>The whole-program solve over the scan's fixed point.
/// <para>Phase 1, load (<see cref="Load"/>): the engine's live set (Reach/Dataflow): every live method imported (its body kept for
/// lowering) and summarized (Summary.cs), the live constructed types, and the slots the summaries call. The solver reaches nothing
/// itself: the engine's fixed point is the program (SPEC 2.1).</para>
/// <para>Phase 2, solve (<see cref="Solve"/>): the program's solution over what was loaded: method ids in a stable
/// order, dispatch targets, receiver types, and the may-facts (Mods, release effects, escape, signatures), each solved
/// when first asked for. Every fact only grows and the solution is the least fixed point, so it does not depend on the
/// order of the worklist.</para>
/// <para>Lowering then plans and lowers each method of the frozen live list, taking the body loaded here (Lower/LowerJobs.cs). Nothing
/// is imported late: a method lowering asks for that the load does not have is the closed world's error (ClosedMiss).</para></summary>
public sealed partial class Solver
{
    readonly IReachHost _host;
    readonly Dictionary<MethodDesc, ImportedMethod?> _units = new();
    readonly List<MethodDesc> _order = [];
    readonly List<MethodDesc> _slots = [];
    readonly HashSet<MethodDesc> _slotSet = [];
    readonly List<TypeDesc> _constructed = [];
    readonly HashSet<TypeDesc> _constructedSet = [];
    readonly HashSet<MethodDesc> _taken = [];
    /// <summary>IL2NATIVE_MEM_TRACE=1: the load's counts on stderr.</summary>
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_MEM_TRACE") == "1";

    public Solver(IReachHost host) { _host = host; }
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    static readonly bool s_heap = Environment.GetEnvironmentVariable("IL2NATIVE_MEM_TRACE_HEAP") == "1";

    /// <summary>Methods imported here that lowering never took (their import was work for nothing).</summary>
    public int Unused => _units.Count(u => u.Value != null && !_taken.Contains(u.Key));

    // ------------------------------------------------------------------ phase 1: load

    /// <summary>The loaded methods code outside the IR calls (the compile's roots, the engine's edges the IR does not show), for the
    /// type sets' unknown parameters.</summary>
    readonly List<MethodDesc> _externalRoots = [];

    /// <summary>The fixed point's live set: each method with its specialised body and summary (<paramref name="units"/>, in the order of
    /// <paramref name="methods"/>: the specialisation after the freeze, Lower/ClosedPath.cs Specialise; the solver imports nothing) and its
    /// summary's slots taken, the constructed types; <paramref name="external"/>: the methods among them that code outside the IR calls.
    /// Then the box-from-id types. The node ids the solve keys by (SlotCalls, Delegates, ExactTypes) are the specialised bodies' own.</summary>
    public void Load(IReadOnlyList<MethodDesc> methods, IReadOnlyList<ImportedMethod?> units, IEnumerable<TypeDesc> constructed, HashSet<MethodDesc> external)
    {
        for (int i = 0; i < methods.Count; i++)
        {
            var m = methods[i];
            if (_units.ContainsKey(m)) continue;
            _order.Add(m);
            if (external.Contains(m)) _externalRoots.Add(m);
            var u = units[i];
            _units[m] = u;
            if (u?.Summary is not { } s) continue;
            foreach (var slot in s.Slots) if (_slotSet.Add(slot)) _slots.Add(slot);
        }
        foreach (var t in constructed) if (_constructedSet.Add(t)) _constructed.Add(t);
        BoxesFromIds();
        if (s_trace) Console.Error.WriteLine($"mem: loaded {_units.Count} methods ({_units.Count(u => u.Value?.Summary != null)} imported), {_slots.Count} slots, {_constructed.Count} constructed types; {_clock.ElapsedMilliseconds} ms, live heap {(s_heap ? GC.GetTotalMemory(true) / (1 << 20) : -1)} MB, peak {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
    }

    /// <summary>The summaries of the methods loaded, in load order.</summary>
    public IEnumerable<MethodSummary> ReachedSummaries()
    {
        foreach (var u in _units.Values) if (u?.Summary is { } s) yield return s;
    }

    /// <summary>The method as loaded here, for lowering (once: its body belongs to the lowering from then on), or null
    /// when it was not loaded here.</summary>
    /// <summary>What <see cref="Take"/> would return, without taking it (F2's waves decide whether a method joins one).</summary>
    public ImportedMethod? Peek(MethodDesc m) => _units.TryGetValue(m, out var u) && u != null && !_taken.Contains(m) ? u : null;

    public ImportedMethod? Take(MethodDesc m)
    {
        if (!_units.TryGetValue(m, out var u) || u == null || !_taken.Add(m)) return null;
        _units[m] = new ImportedMethod(m) { Summary = u.Summary }; // (the body is the lowering's now: let it go after)
        return u;
    }

    /// <summary>The callees (as the summary names them: a constructor by its target, a virtual call by its slot) that a
    /// body calls inside a try region: an exception from them may be caught and the method go on. A call outside every
    /// try that does not return leaves the method by its exception.</summary>
    HashSet<MethodDesc> CalledInTry(FBody body)
    {
        var r = new HashSet<MethodDesc>();
        foreach (var b in body.Blocks)
        {
            bool inTry = false;
            for (var x = b.Region; !x.IsNull && !inTry; x = x.Parent) inTry = x.Kind == Il2Native.IL.Ir.RegionKind.Try;
            if (!inTry) continue;
            foreach (var n in b.Code)
            {
                if (n.X is MethodDesc m)
                {
                    if (n.Op == Il2Native.IL.Ir.Opc.NewObj) r.Add(_host.ConstructorTarget(m));
                    else if (n.Op is Il2Native.IL.Ir.Opc.Call or Il2Native.IL.Ir.Opc.LdFtn or Il2Native.IL.Ir.Opc.LdVirtFtn) r.Add(m);
                    // (a static constructor the call or the construction may start: Summary's Initializes rules)
                    if (m.OwningType.GetStaticConstructor() is { } mc) r.Add(mc);
                }
                // (a static of a type, read or written: its static constructor may start here)
                if (n.Op is Il2Native.IL.Ir.Opc.LdSFld or Il2Native.IL.Ir.Opc.StSFld or Il2Native.IL.Ir.Opc.LdSFldA && n.X is FieldDesc sf && sf.OwningType.GetStaticConstructor() is { } sc) r.Add(sc);
            }
        }
        return r;
    }

    /// <summary>A method that only throws (no return in its body: a throw helper).</summary>
    bool NeverReturns(MethodDesc m) => _units.TryGetValue(m, out var u) && u?.Summary is { MayReturn: false };

    public MethodSummary? SummaryOf(MethodDesc m) => _units.TryGetValue(m, out var u) ? u?.Summary : null;
    public List<TypeDesc> ConstructedList => _constructed;
    public List<MethodDesc> SlotList => _slots;
    public HashSet<MethodDesc> LoweredSet() => new(_taken);
    public HashSet<MethodDesc> ReachedSet() { var r = new HashSet<MethodDesc>(); foreach (var m in _order) if (_units[m] is { Summary: not null }) r.Add(m); return r; }

    static readonly bool s_verify = Environment.GetEnvironmentVariable("IL2NATIVE_VERIFY") == "1";

    // ------------------------------------------------------------------ phase 2: solve

    /// <summary>The solution over what was loaded (section 3). Called once the load is done.</summary>
    public MethodDesc? Entry { get; set; }

    public ProgramSolution Solve()
    {
        var sol = new ProgramSolution(_host) { Entry = Entry, FinalRound = _host.FinalRound };
        // (ObjectMarks' [ReleasesDependents] contract: dependents exist only once WeakSlots.LinkDependent or
        // ExchangeDependent can run. The load has every method lowering lowers (nothing is imported late: Lower/LowerJobs.cs), so the
        // rule holds from the first solve)
        var state = ProgramState.Of(_order.Count > 0 ? _order[0].Context : null);
        if (_order.Any(ProgramState.IsDependentSetter)) state.DependentsSeen = true;
        bool skip = !state.DependentsSeen;
        sol.DependentsReleased = !skip;
        foreach (var m in _order)
        {
            // (an ILLink substitution's stub: it returns its constant and does nothing else, so it is in the solution with
            // no effects; out of it, every call of it was a call the solve cannot see, Wild. EventSource.IsEnabled is
            // one, on ArrayPool's paths)
            if (_units[m] is { Summary: null, Substituted: true, Error: null } su) su.Summary = new MethodSummary(m) { MayReturn = true };
            if (_units[m] is { Summary: { } s } u) sol.AddMethod(m, s, null, null,
                u.Flat is { } tb ? CalledInTry(tb) : u.Flat == null && (u.Il == null || u.Substituted) ? [] : null);
        }
        foreach (var t in _constructed) sol.AddConstructed(t);
        foreach (var slot in _slots) sol.AddSlot(slot);
        sol.EndReach();
        Il2Native.IL.Lower.PhaseLog.Mark("   summaries");
        // (Specialise's out parameter can be written before it throws: a unit with an error has none)
        sol.FlatBodies = m => _units.TryGetValue(m, out var u) && u is { Error: null, Substituted: false } ? u.Flat : null;
        // (the address sites' index of calls, Memory/AddressSites.cs: the type sets and the groups ask it)
        sol.PrepareAddressSites();
        // (the type sets on every solve: nothing is imported late)
        sol.SolveTypeSets(_externalRoots); sol.DumpTypeSets(); Il2Native.IL.Lower.PhaseLog.Mark("   type sets");
        sol.SolveSiteTokens(_externalRoots); if (sol.SiteTokensSolved) Il2Native.IL.Lower.PhaseLog.Mark("   site tokens");
        // (the released types before the groups: the groups' proofs (OwnedStores, through the owners' body flows) ask
        // for the solved facts, whose release effects are made from them once; asked before, every method released
        // anything and the facts stayed Wild for the round. They read only the type sets, solved above)
        // (each body's released types on every core, in three steps: its walks record what they ask of the type sets (FieldHolds,
        // ElementsHold: a key no operation named gets its variable then, so the asks are made here on this thread, in the order the
        // bodies one after the other made them), the answers are made in that order, and the walks run again reading their answers)
        var rel = new List<(MethodDesc M, ImportedMethod U)>();
        foreach (var m in _order) if (_units[m] is { Summary: { } } u) rel.Add((m, u));
        var asks = new List<(FieldDesc? F, TypeDesc? E)>?[rel.Count];
        var answers = new List<IEnumerable<TypeDesc>?>?[rel.Count];
        var released = new TypeDesc[]?[rel.Count];
        var returning = new (TypeDesc, int, FieldDesc?, MethodDesc?)[]?[rel.Count];
        Func<FNode, IEnumerable<TypeDesc>?>? Exact(MethodDesc m) => sol.TypeSetsSolved ? n => sol.ExactTypesById(m, n.Id) : null;
        Il2Native.IL.Ir.Work.Each(rel.Count, k =>
        {
            if (rel[k].U.Flat is not { } b) return;
            var l = new List<(FieldDesc? F, TypeDesc? E)>();
            ProgramSolution.HoldsAsk record = (f, e) => { l.Add((f, e)); return null; };
            var exact = Exact(rel[k].M);
            ProgramSolution.ReleasedTypes(b, skip, exact: exact, holds: sol, ask: record, asksOnly: true);
            ProgramSolution.ReleasedOnReturn(b, skip, NeverReturns, exact, sol, record, asksOnly: true);
            if (l.Count > 0) asks[k] = l;
        }, per: 16);
        for (int k = 0; k < rel.Count; k++)
            if (asks[k] is { } l)
            {
                var a = answers[k] = new List<IEnumerable<TypeDesc>?>(l.Count);
                foreach (var (f, e) in l) a.Add(f != null ? sol.FieldHolds(f) : sol.ElementsHold(e!));
            }
        Il2Native.IL.Ir.Work.Each(rel.Count, k =>
        {
            var u = rel[k].U;
            int next = 0;
            var a = answers[k];
            ProgramSolution.HoldsAsk replay = (f, e) => a![next++];
            var exact = Exact(rel[k].M);
            released[k] = u.Flat is { } b ? ProgramSolution.ReleasedTypes(b, skip, exact: exact, holds: sol, ask: replay) : u.Flat == null && (u.Il == null || u.Substituted) ? [] : null;
            returning[k] = u.Flat is { } rb ? ProgramSolution.ReleasedOnReturn(rb, skip, NeverReturns, exact, sol, replay) : u.Flat == null && (u.Il == null || u.Substituted) ? [] : null;
            if (next != (a?.Count ?? 0)) throw new InvalidOperationException($"released types: {rel[k].M}: the replay asked {next} of {a?.Count ?? 0} answers");
        }, per: 16);
        for (int k = 0; k < rel.Count; k++)
        {
            var (m, u) = rel[k];
            sol.SetReleased(m, released[k], returning[k]);
            if (s_verify && u.Flat is { } vb && ProgramSolution.ReleaseViolations(vb, skip, Exact(m)) is { Count: > 0 } bad)
                throw new InvalidOperationException("release effects: " + m + ": " + string.Join("; ", bad));
        }
        Il2Native.IL.Lower.PhaseLog.Mark("   released");
        sol.ReleasedSet = true;
        // (stage 1 of the memory solve (ME-B.3): the call graph once, and each held body's local flow once, on all cores; the groups,
        // the owners' iteration and lowering's plans of the same bodies read them, CallGraph.cs, Owners.cs FlowLocal)
        _ = sol.CallGraph;
        OwnerFacts.PrepareFlows(sol);
        Il2Native.IL.Lower.PhaseLog.Mark("   flows");
        sol.SolveGroups();
        Il2Native.IL.Lower.PhaseLog.Mark("   groups");
        // (the freeze, last in the solve: every whole-program answer lowering reads, the ownership facts among them, is
        // computed here; lowering, parallel, only reads)
        sol.Freeze();
        Il2Native.IL.Lower.PhaseLog.Mark("   freeze");
        if (s_trace) Console.Error.WriteLine($"mem: solved {sol.Methods.Count} methods, {sol.Slots.Count} slots; {_clock.ElapsedMilliseconds} ms");
        _solution = sol;
        return sol;
    }

    ProgramSolution? _solution;

    /// <summary>After lowering: how the reach phase matched it, and the solved facts' share (IL2NATIVE_MEM_TRACE).</summary>
    public void Report()
    {
        if (s_trace && _solution is { } sol && sol.Methods.Count > 0)
        {
            // (after lowering, so after Signatures.Compute filled the intrinsic table; solved here if no plan asked)
            long t0 = _clock.ElapsedMilliseconds;
            int all = 0, tame = 0, lib = 0, libTame = 0;
            foreach (var m in sol.Methods.Items)
            {
                bool core = m.OwningType is MetadataType { Module: var mod } && mod == m.Context.SystemModule;
                bool t = !sol.Facts(m).Mods.Wild;
                all++; if (t) tame++;
                if (core) { lib++; if (t) libTame++; }
            }
            Console.Error.WriteLine($"mem: release effects Wild for {sol.Methods.Items.Count(m => sol.Facts(m).ReleaseEffects.Wild)} methods; {sol.DestroyReport}; facts {sol.FactsTime.Release} ms release targets ({sol.FactsTime.ReleaseNodes} release nodes), {sol.FactsTime.Graph} ms graph, {sol.FactsTime.Solve} ms fixed point");
            Console.Error.WriteLine($"mem: Mods not Wild for {tame} of {all} methods, {libTame} of {lib} CoreLib methods ({(lib == 0 ? 0 : 100.0 * libTame / lib):F1}%); facts solved in {_clock.ElapsedMilliseconds - t0} ms");
        }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_MEM_WHY") is { Length: > 0 } why && _solution is { } ws)
            foreach (var wm in ws.Methods.Items.Where(x => x.ToString()!.Contains(why, StringComparison.Ordinal)).Take(5))
            {
                Console.Error.WriteLine("mem: why Wild " + wm + ": " + ws.WhyWild(wm));
                Console.Error.WriteLine("mem: why Wild on return " + wm + ": " + ws.WhyReturnWild(wm));
            }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_MEM_FACTS_DUMP") is { Length: > 0 } dump && _solution is { } ds && ds.Methods.Count > 0) ds.DumpFacts(dump);
        if (s_trace) Console.Error.WriteLine($"mem: lowering took {_taken.Count} reached methods; {Unused} reached methods never lowered; {_clock.ElapsedMilliseconds} ms since the reach phase began, live heap {(s_heap ? GC.GetTotalMemory(true) / (1 << 20) : -1)} MB, peak {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
    }
}

/// <summary>The program's solution (section 3; the successor of RoundFacts as the facts a plan reads). Method ids are
/// dense and in a stable order (by the method's printed identity); the may-facts are solved when first asked for
/// (Mods and release effects over the call graph's strongly connected components, callees first), so a build that
/// asks for none pays nothing. Facts for a method outside the solution (a late import) are the top: unknown.</summary>
public sealed partial class ProgramSolution
{
    /// <summary>Hook: the objects of an exact type t made at run time are universal templates' (Holder&lt;__UniversalCanon&gt;
    /// for IGet&lt;Pair&gt;), which no CanCastTo finds; they join t's cone. Without universal code there is no implementation: the cone is unchanged.</summary>
    partial void UniversalConeHook(TypeDesc t, ref int[] cone);

    readonly IReachHost _host;
    /// <summary>Lowering expands a call of the method in place (an intrinsic: IReachHost.LoweredInline).</summary>
    public bool LoweredInline(MethodDesc m) => _host.LoweredInline(m);
    /// <summary>The method a constructor call becomes (string's static Ctor), or the constructor itself.</summary>
    internal MethodDesc ConstructorTarget(MethodDesc ctor) => _host.ConstructorTarget(ctor);
    internal Func<MethodDesc, FBody?>? FlatBodies;
    /// <summary>A covered method's specialised body, flat and frozen (ImportedMethod.Flat), kept for the whole compile: what the solve, the
    /// plans and the inliner read (read only: a lowering job and a prototype thaw a copy). Null: none (no IL, a substitution, a failed
    /// specialisation).</summary>
    public FBody? FlatBody(MethodDesc m) => FlatBodies?.Invoke(m);
    readonly IdTable<MethodDesc> _methods = new();
    readonly IdTable<TypeDesc> _types = new();
    /// <summary>The methods of the solution, by MethodId (assigned on first use, in stable order).</summary>
    public IdTable<MethodDesc> Methods { get { EnsureIds(); return _methods; } }
    /// <summary>Type ids: the constructed types first (in stable order), then declared types a Cone names.</summary>
    public IdTable<TypeDesc> Types { get { EnsureIds(); return _types; } }
    public readonly KeyTable Keys = new();
    public readonly SiteTable Sites = new();
    readonly SetPool _pool = new();
    SetPool?[]? _workerPools;
    /// <summary>The solution's set pool. While the lowering jobs run (WorkerPools), a pool worker's own (Work.WorkerIndex): a pool is not
    /// thread-safe, and the sets are equal by content (IdSet.Equals, GetHashCode), so which pool interned a set changes no answer.</summary>
    public SetPool Pool => _workerPools is { } wp && Il2Native.IL.Ir.Work.WorkerIndex is var w and >= 0 && w < wp.Length ? wp[w] ??= new SetPool() : _pool;
    /// <summary>The lowering jobs start (true: a pool per worker, made on first use) or end (false: the workers' pools let go).</summary>
    internal void WorkerPools(bool on) => _workerPools = on ? new SetPool?[Il2Native.IL.Ir.Work.PoolSize] : null;
    readonly List<MethodDesc> _arrival = [];
    readonly Dictionary<MethodDesc, MethodSummary> _summaries = new();
    readonly List<TypeDesc> _constructed = [];
    public readonly List<MethodDesc> Slots = [];
    readonly Dictionary<MethodDesc, MethodDesc[]> _targets = new();
    MethodFacts[]? _facts;
    bool _frozen;

    internal ProgramSolution(IReachHost host) { _host = host; }
    /// <summary>A method's kept raw body, read only (IReachHost.RawBody: never imported again).</summary>
    internal FBody? RawBody(MethodDesc m) => _host.RawBody(m);

    internal void SetReleased(MethodDesc m, TypeDesc[]? released, (TypeDesc, int, FieldDesc?, MethodDesc?)[]? releasedReturning)
    {
        _released[m] = released; _releasedReturning[m] = releasedReturning;
    }

    internal void AddMethod(MethodDesc m, MethodSummary s, TypeDesc[]? released = null, (TypeDesc, int, FieldDesc?, MethodDesc?)[]? releasedReturning = null, HashSet<MethodDesc>? calledInTry = null)
    {
        _arrival.Add(m); _summaries[m] = s; _released[m] = released; _releasedReturning[m] = releasedReturning; _inTry[m] = calledInTry;
    }

    /// <summary>The released types of the blocks from which the method can still return (ReleasedTypes over them):
    /// what a release on a run that returns can be. Null: not known.</summary>
    readonly Dictionary<MethodDesc, (TypeDesc Type, int Arg, FieldDesc? Static, MethodDesc? Getter)[]?> _releasedReturning = new();

    /// <summary>Per method, the callees called inside a try region (null: not known, every call counts as one).</summary>
    readonly Dictionary<MethodDesc, HashSet<MethodDesc>?> _inTry = new();
    KeySet[]? _returnMods, _local;
    List<(int Callee, bool Full)>[]? _rsucc;
    /// <summary>Per method, the return-path effects of its calls that are taken at the call site instead of the callee's
    /// (ElementsClearedIn).</summary>
    KeySet?[]? _retExtra;

    /// <summary>Array.Clear(Array), Array.Clear(Array, int, int) and Il2NativeArrays.ClearCounted: on the runs that
    /// return, each writes only the elements of the array it is given, zeros over them, and releases their old values
    /// (Array.Mono.cs, Boundary/Arrays.cs: ClearCounted's ClearElements when the elements hold counts, else the raw
    /// clears). By name, a contract of this repository's files.</summary>
    static bool ClearsElements(MethodDesc c) => c.Signature.Length is 1 or 3 && c.OwningType is MetadataType t && t.Module == t.Context.SystemModule
        && (c.GetName() == "Clear" && t.GetName() == "Array" && t.GetNamespace() == "System" || c.GetName() == "ClearCounted" && t.GetName() == "Il2NativeArrays" && t.GetNamespace() == "Il2Native.Runtime");

    /// <summary>A clear's effects at a call site (ClearsElements), on its returning runs, when the type sets know the
    /// array and no element type it can be holds a count: the elements' keys, nothing released. Null: not such a call,
    /// or not known (the callee's own effects).</summary>
    public KeySet? ElementsClearedAt<T>(MethodDesc caller, T call) where T : Il2Native.IL.Ir.IIrNode<T>
    {
        if (!TypeSetsSolved || call.Op != Il2Native.IL.Ir.Opc.Call || call.X is not MethodDesc c || !ClearsElements(c) || call.ArgCount == 0) return null;
        if (ExactTypes(caller, call.Arg(0)) is not { } ts) return null;
        var keys = new List<int>();
        foreach (var t in ts)
        {
            if (t is not ArrayType at || Il2Native.IL.Ir.Kinds.Counted(at.ElementType)) return null;
            keys.Add(Keys.Intern(MemKey.Elem(at.ElementType)));
        }
        return new KeySet(Pool.Of(keys.Distinct().OrderBy(k => k).ToList()), false);
    }

    /// <summary>ElementsClearedAt joined over every call of the callee in the caller's body; null when one is not known.</summary>
    KeySet? ElementsClearedIn(MethodDesc caller, MethodDesc callee)
    {
        if (!TypeSetsSolved || !ClearsElements(callee) || FlatBody(caller) is not { } body) return null;
        KeySet? r = null;
        foreach (var b in body.Blocks)
            foreach (var x in b.Code)
                if (x.Op == Il2Native.IL.Ir.Opc.Call && x.X is MethodDesc xm && xm == callee)
                {
                    if ((Il2Native.IL.Ir.CallKind)x.Sub != Il2Native.IL.Ir.CallKind.Direct || ElementsClearedAt(caller, x) is not { } e) return null;
                    r = r == null ? e : Join(r.Value, e);
                }
        return r;
    }

    /// <summary>IL2NATIVE_MEM_WHY, for the runs that return: the chain of return-path edges to the first method whose own
    /// effects, or a callee's whole Mods or release effects, make the ReturnMods Wild.</summary>
    internal string WhyReturnWild(MethodDesc root)
    {
        int r0 = MethodId(root);
        if (r0 < 0) return "outside the solution";
        if (!ReturnMods(root).Wild) return "not Wild on return: " + string.Join(", ", ReturnMods(root).Keys.Items.ToArray().Select(k => Keys[k] + " #" + k));
        var parent = new Dictionary<int, int> { [r0] = -1 };
        var q = new Queue<int>();
        q.Enqueue(r0);
        string Chain(int i) { var l = new List<string>(); for (int x = i; x >= 0; x = parent[x]) l.Add(Methods[x].ToString()!); l.Reverse(); return string.Join(" -> ", l); }
        while (q.Count > 0)
        {
            int i = q.Dequeue();
            if (_local![i].Wild) return "its own effects (" + WhyWild(Methods[i]).Split(':')[0] + "): " + Chain(i);
            var sig = SignaturesComputed ? _facts![i].Signature : null;
            var rt = (_releasedReturning.GetValueOrDefault(Methods[i]) ?? [(Object, -1, null, null)]).Where(e => !(e.Arg >= 0 && sig != null && e.Arg < sig.Params.Length && sig.Params[e.Arg] == ParamConv.Lend) && !(e.Static != null && Persistent(e.Static)) && !(e.Getter != null && PersistentGetter(e.Getter)) && DestroyEffects(e.Type).Wild).Select(e => e.Type + (e.Arg >= 0 ? " (parameter " + e.Arg + ")" : "")).ToList();
            if (rt.Count > 0) return "its releases on returning runs, of " + string.Join(", ", rt) + ": " + Chain(i);
            foreach (var (j, full) in _rsucc![i])
            {
                if (full && (_facts![j].Mods.Wild || _facts[j].ReleaseEffects.Wild)) return "a call inside a try of a Wild method: " + Chain(i) + " -> " + Methods[j] + "; " + WhyWild(Methods[j]);
                if (!full && _returnMods![j].Wild && parent.TryAdd(j, i)) q.Enqueue(j);
            }
        }
        return "no cause found";
    }

    /// <summary>The keys the method may write on the runs that return normally (or that it ends itself): its own
    /// stores and those of its callees, except the callees it calls outside every try region that never return (a
    /// throw helper: if it runs, the method leaves by its exception, so a caller that gets control back normally saw
    /// none of it), and with only the return-path effects of the callees it calls outside try regions; its releases
    /// count from the blocks that can still return (a handler that only rethrows does not). A borrow whose interval holds the call but no handler it can reach (Borrows.cs) needs only
    /// these; one live into a handler needs <see cref="MethodFacts.Mods"/>. For a method outside the solution: any key.</summary>
    public KeySet ReturnMods(MethodDesc m)
    {
        int id = Methods.IdOf(m);
        if (id < 0) return KeySet.All;
        SolveReturnMods();
        return _returnMods![id];
    }

    /// <summary>The static types of the counted values a method's body may release: its counted values, and the
    /// old values of the counted slots it stores. Null: not known (any type).</summary>
    readonly Dictionary<MethodDesc, TypeDesc[]?> _released = new();

    /// <summary>The types a method's releases can destroy (null: unknown, every type).</summary>
    public IReadOnlyList<TypeDesc>? ReleasedBy(MethodDesc m) => _released.GetValueOrDefault(m);

    /// <summary>The types a body may release: every counted value (a reference: its static type, object when the IR has
    /// none; a struct with references) and every counted slot it stores (the old value goes).</summary>
    /// <summary>The types released on the runs that return (ReleasedTypes over the blocks that can still return), each
    /// with the parameter it is the value of (an Arg, or a cast of one), or -1.</summary>
    internal static (TypeDesc, int, FieldDesc?, MethodDesc?)[] ReleasedOnReturn(FBody body, bool skipDependents, Func<MethodDesc, bool>? neverReturns = null, Func<FNode, IEnumerable<TypeDesc>?>? exact = null, ProgramSolution? holds = null, HoldsAsk? ask = null, bool asksOnly = false)
    {
        var all = ReleasedTypes(body, skipDependents, onlyReturning: true, argsApart: true, neverReturns: neverReturns, exact: exact, holds: holds, ask: ask, asksOnly: asksOnly);
        if (asksOnly) return [];
        var r = new List<(TypeDesc, int, FieldDesc?, MethodDesc?)>();
        foreach (var t in all) r.Add((t, -1, null, null));
        var obj = body.Method.Context.GetWellKnownType(WellKnownType.Object);
        // (the values read from a static readonly field, apart: if the field is persistent, ProgramSolution.Persistent,
        // the object outlives every release of them)
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Kind != Il2Native.IL.Ir.VK.Ref) continue;
                var nt = n.Type == null ? obj : !n.Type.IsValueType ? n.Type : n.Type;
                if (StaticReadOnlyLoad(n) is { } sf) foreach (var et in exact?.Invoke(n) ?? [nt]) r.Add((et, -1, sf, null));
                // (the result of a direct call, apart: a getter of a persistent static returns an object a release
                // cannot free, ProgramSolution.PersistentGetter)
                else if (GetterCall(n) is { } gm) foreach (var et in exact?.Invoke(n) ?? [nt]) r.Add((et, -1, null, gm));
            }
        return r.Distinct().OrderBy(e => StableKey.Of(e.Item1), StringComparer.Ordinal).ThenBy(e => e.Item2)
            .ThenBy(e => e.Item3 == null ? "" : StableKey.Of(e.Item3), StringComparer.Ordinal).ThenBy(e => e.Item4 == null ? "" : StableKey.Of(e.Item4), StringComparer.Ordinal).ToArray();
    }

    /// <summary>The direct, static, parameterless callee a value is the result of (or a cast of one), or null.</summary>
    static MethodDesc? GetterCall<T>(T n) where T : IIrNode<T>
    {
        if (IsForward(n)) n = n.Arg(0);
        return n.Op == Il2Native.IL.Ir.Opc.Call && (Il2Native.IL.Ir.CallKind)n.Sub == Il2Native.IL.Ir.CallKind.Direct && n.ArgCount == 0 && n.X is MethodDesc m && m.Signature.IsStatic ? m : null;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, bool> _persistentGetter = new();

    /// <summary>A static method of no parameters every return of which is a read of a persistent static (Persistent),
    /// and that stores nothing and calls nothing (the field's type initializer may run first: a call effect, counted as
    /// the call's): its result is an object no release can free.</summary>
    public bool PersistentGetter(MethodDesc m)
    {
        return _persistentGetter.TryGetValue(m, out var r) ? r : _persistentGetter.GetOrAdd(m, ComputePersistentGetter);
    }

    bool ComputePersistentGetter(MethodDesc m)
    {
        bool r = false;
        try
        {
            if (Covers(m) && RawBody(m) is { } body)
            {
                bool any = false, ok = true;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (n.Op == Il2Native.IL.Ir.Opc.Ret) { any = true; if (n.ArgCount != 1 || StaticReadOnlyLoad(n.Arg(0)) is not { } f || !Persistent(f)) ok = false; }
                        else if (n.Op is Il2Native.IL.Ir.Opc.Call or Il2Native.IL.Ir.Opc.CallI or Il2Native.IL.Ir.Opc.NewObj or Il2Native.IL.Ir.Opc.StFld or Il2Native.IL.Ir.Opc.StSFld or Il2Native.IL.Ir.Opc.StElem or Il2Native.IL.Ir.Opc.StInd or Il2Native.IL.Ir.Opc.CpBlk or Il2Native.IL.Ir.Opc.VarSt) ok = false;
                    }
                r = any && ok;
            }
        }
        catch (Exception) { r = false; }
        return r;
    }

    /// <summary>The static readonly field a value is read from (LdSFld, or a cast of one), or null.</summary>
    static FieldDesc? StaticReadOnlyLoad<T>(T n) where T : IIrNode<T>
    {
        if (IsForward(n)) n = n.Arg(0);
        return n.Op == Il2Native.IL.Ir.Opc.LdSFld && n.X is FieldDesc f && f.IsStatic && f.IsInitOnly && !f.IsThreadStatic ? f : null;
    }


    /// <summary>What every summary stores, indexed once (a scan of all summaries for each static or field asked about was
    /// quadratic): per key the methods that store it in order of the methods and how many times each, the keys whose
    /// field address is taken, and per static the methods that write it (its keys or StaticsWritten).</summary>
    internal sealed class StoreIndexData
    {
        public readonly Dictionary<MemKey, List<(MethodDesc M, int N)>> Stores = new();
        public readonly HashSet<MemKey> AddrFields = new();
        public readonly Dictionary<FieldDesc, List<MethodDesc>> StaticWriters = new();
        /// <summary>Per static (its typical definition), the methods whose StaticsWritten has it, in method order.</summary>
        public readonly Dictionary<FieldDesc, List<MethodDesc>> StaticsWrittenBy = new();
        public bool AnyMissing;
    }


    /// <summary>The methods that store the static (its key or its StaticsWritten), in method order.</summary>
    internal List<MethodDesc> StaticWritersOf(FieldDesc f) => StoreIdx.StaticWriters.GetValueOrDefault(f) ?? [];

    /// <summary>Some method has no summary (it could store anything).</summary>
    internal bool AnyMissingSummary => StoreIdx.AnyMissing;

    /// <summary>The methods whose StaticsWritten has the static, in method order.</summary>
    internal List<MethodDesc> StaticsWrittenByOf(FieldDesc f) => StoreIdx.StaticsWrittenBy.GetValueOrDefault(f) ?? [];

    /// <summary>The methods that store the key and how many times each, in method order.</summary>
    internal List<(MethodDesc M, int N)> StoresOfKey(MemKey key) => StoreIdx.Stores.GetValueOrDefault(key) ?? [];

    /// <summary>Some method takes the address of the field.</summary>
    internal bool AddressTaken(MemKey fieldKey) => StoreIdx.AddrFields.Contains(fieldKey);

    StoreIndexData? _storeIdx;

    internal StoreIndexData StoreIdx
    {
        get
        {
            if (_storeIdx != null) return _storeIdx;
            var d = new StoreIndexData();
            var counts = new Dictionary<MemKey, int>();
            var written = new HashSet<FieldDesc>();
            foreach (var m in Methods.Items)
            {
                if (!_summaries.TryGetValue(m, out var su) || su == null) { d.AnyMissing = true; continue; }
                counts.Clear(); written.Clear();
                foreach (var k in su.Stores) counts[k] = counts.GetValueOrDefault(k) + 1;
                foreach (var (k, n) in counts)
                {
                    if (!d.Stores.TryGetValue(k, out var l)) d.Stores[k] = l = [];
                    l.Add((m, n));
                    if (k.Kind == KeyKind.Static && k.Target is FieldDesc sf) written.Add(sf);
                }
                foreach (var (sf, _, addr) in su.FieldStores) if (addr) d.AddrFields.Add(MemKey.Field(sf));
                foreach (var x in su.StaticsWritten)
                {
                    var tf = x.GetTypicalFieldDefinition();
                    written.Add(tf);
                    if (!d.StaticsWrittenBy.TryGetValue(tf, out var wl)) d.StaticsWrittenBy[tf] = wl = [];
                    if (wl.Count == 0 || wl[^1] != m) wl.Add(m);
                }
                foreach (var fd in written)
                {
                    if (!d.StaticWriters.TryGetValue(fd, out var l)) d.StaticWriters[fd] = l = [];
                    l.Add(m);
                }
            }
            return _storeIdx = d;
        }
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<FieldDesc, bool> _persistent = new();

    /// <summary>A static readonly field that, once set, holds its object for the program's life (a persistent
    /// static): only its type's static constructor stores it, at one store outside any loop; no code
    /// takes its address; reflection cannot set it (no FieldInfo.SetValue reached). A release of a value read from it
    /// then frees nothing. Needs the constant propagation's record of statics written (off with IL2NATIVE_NO_SCCP).</summary>
    public bool Persistent(FieldDesc f)
    {
        f = f.GetTypicalFieldDefinition();
        return _persistent.TryGetValue(f, out var r) ? r : _persistent.GetOrAdd(f, ComputePersistent);
    }

    bool ComputePersistent(FieldDesc f)
    {
        if (!f.IsStatic || !f.IsInitOnly || f.IsThreadStatic) return false;
        // (hook B, only a field reflection can set; ReflectionSetsFields for every field until piece lands)
        if (ReflectionSettable(f)) return false;
        var key = MemKey.Static(f);
        var writers = new List<MethodDesc>();
        // (the methods that store the static, in method order: one pass over every summary for all statics, StoreIdx)
        {
            foreach (var m in StaticWritersOf(f))
            {
                var su = _summaries[m];
                if (!m.IsStaticConstructor || m.OwningType.GetTypeDefinition() != f.OwningType.GetTypeDefinition()) return false;
                if (su.Stores.Count(x => x == key) > 1) return false;
                // (each instantiation's static constructor writes its own instantiation's field)
                writers.Add(m);
            }
        }
        // (the store outside every loop of the constructor, and no address of the field taken in it)
        foreach (var writer in writers)
        try
        {
            if (RawBody(writer) is not { } body) return false;
            var looping = body.OnCycle();
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                {
                    if (n.Op == Il2Native.IL.Ir.Opc.LdSFldA && n.X is FieldDesc af && af.GetTypicalFieldDefinition() == f) return false;
                    if (n.Op == Il2Native.IL.Ir.Opc.StSFld && n.X is FieldDesc sf && sf.GetTypicalFieldDefinition() == f && looping[b.Ix]) return false;
                }
        }
        catch (Exception) { return false; }
        return true;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<FieldDesc, bool> _cctorOnly = new();

    /// <summary>A static field no code stores but its own type's static constructor: no other method stores it or takes
    /// its address (the summaries' StaticsWritten), and reflection cannot set it. Weaker than Persistent (any number of
    /// stores in the constructor, loops included, and no readonly needed): what a loop reads of it outside that
    /// constructor is the same at every turn (IL/Opt/StaticLoads.cs, the IL front end's StableStatics).</summary>
    public bool WrittenOnlyByOwnCctor(FieldDesc f)
    {
        f = f.GetTypicalFieldDefinition();
        return _cctorOnly.TryGetValue(f, out var r) ? r : _cctorOnly.GetOrAdd(f, ComputeCctorOnly);
    }

    bool ComputeCctorOnly(FieldDesc f)
    {
        bool r = f.IsStatic && !f.IsThreadStatic;
        if (r)
        {
            // (hook B, as in ComputePersistent)
            if (ReflectionSettable(f)) r = false;
        }
        if (r)
        {
            // (a method without a summary could store anything; else only the static constructor of its own type may store it)
            if (AnyMissingSummary) r = false;
            else
                foreach (var m in StaticWritersOf(f))
                    if (!m.IsStaticConstructor || m.OwningType.GetTypeDefinition() != f.OwningType.GetTypeDefinition()) { r = false; break; }
        }
        return r;
    }

    static bool DerivesFrom(TypeDesc? t, string ns, string name)
    {
        for (; t != null; t = t.BaseType) if (t is MetadataType mt && mt.GetName() == name && mt.GetNamespace() == ns) return true;
        return false;
    }

    /// <summary>Per reference variable whose address the body never takes (no LocA), the static types of the values it
    /// stores into it (null for a null): the only things the variable can hold.</summary>
    static Dictionary<int, List<TypeDesc?>> VarStores(FBody body)
    {
        var taken = new HashSet<int>();
        var r = new Dictionary<int, List<TypeDesc?>>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Il2Native.IL.Ir.Opc.LocA) taken.Add((int)n.I);
                else if (n.Op == Il2Native.IL.Ir.Opc.VarSt && n.ArgCount > 0)
                {
                    if (!r.TryGetValue((int)n.I, out var l)) r[(int)n.I] = l = [];
                    var v = n.Arg(0);
                    if (v.Op != Il2Native.IL.Ir.Opc.LdNull && !l.Contains(v.Type)) l.Add(v.Type);
                }
            }
        foreach (int t in taken) r.Remove(t);
        // (a struct argument's or a parameter's own storage may hold what the caller put there)
        foreach (var k in r.Keys.ToList()) if (body.Var(k).ArgIndex >= 0) r.Remove(k);
        return r;
    }

    static bool IsForward<T>(T n) where T : IIrNode<T> => n.Op is Il2Native.IL.Ir.Opc.CastClass or Il2Native.IL.Ir.Opc.IsInst
        || n.Op == Il2Native.IL.Ir.Opc.Call && n.ArgCount == 1 && n.X is MethodDesc m && m.GetName() == "As" && m.OwningType is MetadataType t && t.GetName() == "Unsafe";

    /// <summary>What a field (or, field null, the elements of arrays of an element type) holds, as ReleasedTypes asks it of the type sets
    /// (FieldHolds, ElementsHold): the released step's record and replay of the asks (Solver.Solve).</summary>
    internal delegate IEnumerable<TypeDesc>? HoldsAsk(FieldDesc? field, TypeDesc? elementType);

    internal static TypeDesc[] ReleasedTypes(FBody body, bool skipDependents = false, bool onlyReturning = false, bool argsApart = false, Func<MethodDesc, bool>? neverReturns = null, Func<FNode, IEnumerable<TypeDesc>?>? exact = null, ProgramSolution? holds = null, HoldsAsk? ask = null, bool asksOnly = false)
    {
        // (asksOnly: only the walk, for its asks of the type sets (ask); the set is not sorted and nothing is returned)
        // (holds: the solution whose type sets say what a field or an element can hold, for the old value a store of a
        // reference into one releases; not solved: the declared type's cone)
        if (holds is { TypeSetsSolved: false }) holds = null;
        // (onlyReturning: the blocks from which a return is reachable, through branches and handlers; a block that can
        // only end in a throw releases on the way out by its exception; by block index)
        bool[]? returning = null;
        if (onlyReturning)
        {
            var preds = new List<FBlock>?[body.BlockCount];
            void Pred(FBlock t, FBlock b) => (preds[t.Ix] ??= []).Add(b);
            foreach (var b in body.Blocks)
            {
                // (a block that calls a method that never returns goes on only by that call's exception)
                bool stops = false;
                if (neverReturns != null) foreach (var n in b.Code) if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc cm && neverReturns(cm)) { stops = true; break; }
                if (!stops) foreach (var t in b.Succs) Pred(t, b);
                foreach (var t in Il2Native.IL.Ir.Ownership.ExceptionSuccs(b)) Pred(t, b);
            }
            returning = new bool[body.BlockCount];
            var work = new Stack<FBlock>();
            foreach (var b in body.Blocks) if (b.Term is { IsNull: false, Op: Il2Native.IL.Ir.Opc.Ret }) work.Push(b);
            while (work.Count > 0)
            {
                var b = work.Pop();
                if (returning[b.Ix]) continue;
                returning[b.Ix] = true;
                if (preds[b.Ix] is { } ps) foreach (var p in ps) work.Push(p);
            }
            // (a finally or fault block runs on the way to a return too: its end continues to the leave targets)
            foreach (var r in body.Regions)
                if (r.Kind is Il2Native.IL.Ir.RegionKind.Finally or Il2Native.IL.Ir.RegionKind.Fault)
                    foreach (var fb in Il2Native.IL.Ir.Ownership.BlocksWithin(r)) returning[fb.Ix] = true;
        }
        bool dependents = skipDependents && ReleasesDependents(body.Method);
        var set = new HashSet<TypeDesc>();
        var obj = body.Method.Context.GetWellKnownType(WellKnownType.Object);
        void Add(TypeDesc? t, Il2Native.IL.Ir.VK kind)
        {
            // (a reference whose static type is a value type is a box of it: its destroy releases the struct's counted
            // fields, a Nullable's box is one of the underlying type)
            if (kind == Il2Native.IL.Ir.VK.Ref) set.Add(t == null ? obj : !t.IsValueType ? t : t.IsNullable ? t.Instantiation[0] : t);
            else if (kind == Il2Native.IL.Ir.VK.Struct && t != null && Il2Native.IL.Ir.Kinds.Counted(t)) set.Add(t);
        }
        void Slot(TypeDesc? t) { if (t != null && !t.IsPointer && !t.IsByRef && !t.IsFunctionPointer && !t.IsGenericParameter) Add(t, Il2Native.IL.Ir.Kinds.Of(t)); }
        Dictionary<int, List<TypeDesc?>>? varStores = null;
        foreach (var b in body.Blocks)
        {
            if (returning != null && !returning[b.Ix]) continue;
            foreach (var n in b.Phis) One(n);
            foreach (var n in b.Code) One(n);
        }
        if (asksOnly) return [];
        return set.OrderBy(t => StableKey.Of(t), StringComparer.Ordinal).ToArray();

        void One(FNode n)
        {
            {
                // (null, literal strings and type objects hold no count: immortal, FunctionLowering's TypeOf)
                if (n.Op is Il2Native.IL.Ir.Opc.LdNull or Il2Native.IL.Ir.Opc.LdStr or Il2Native.IL.Ir.Opc.TypeOf) return;
                if (dependents && IsBorrow(n)) return;
                // (a parameter's object, or a cast of it, is not the method's to free: the caller holds it for the whole
                // call, or hands its count over at its last use, and then counts that release as its own at the call,
                // Borrows' moved operands. So a method's releases never include its parameters)
                if (n.Kind == Il2Native.IL.Ir.VK.Ref && (n.Op == Il2Native.IL.Ir.Opc.Arg || IsForward(n) && n.Arg(0).Op == Il2Native.IL.Ir.Opc.Arg)) return;
                // (argsApart: the values read from statics and getters are listed apart, ReleasedOnReturn)
                if (argsApart && n.Kind == Il2Native.IL.Ir.VK.Ref && (StaticReadOnlyLoad(n) != null || GetterCall(n) != null)) return;
                // (Generics.New<T..>("Name"): an object of exactly the type its literal names, MethodSummary.NewByName)
                if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc nm && MethodSummary.NewByName(nm, n) is { } made) { set.Add(made.OwningType); return; }
                // (one lowering makes a trap: no value, nothing to release)
                if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc tm && MethodSummary.NewTraps(tm, n)) return;
                // (a reference whose exact types the type sets know: those, not its static type's cone)
                if (n.Kind == Il2Native.IL.Ir.VK.Ref && exact?.Invoke(n) is { } ets) foreach (var et in ets) set.Add(et);
                else Add(n.Type, n.Kind);
                switch (n.Op)
                {
                    case Il2Native.IL.Ir.Opc.StFld or Il2Native.IL.Ir.Opc.StSFld when n.X is FieldDesc f:
                        if (holds != null && !f.FieldType.IsValueType && Il2Native.IL.Ir.Kinds.Of(f.FieldType) == Il2Native.IL.Ir.VK.Ref && (ask != null ? ask(f, null) : holds.FieldHolds(f)) is { } fh) foreach (var h in fh) set.Add(h);
                        else Slot(f.FieldType);
                        break;
                    case Il2Native.IL.Ir.Opc.StElem:
                    {
                        var et = n.Arg(0).Type is ArrayType at ? at.ElementType : n.Arg(2).Type;
                        if (holds != null && et is { IsValueType: false } && Il2Native.IL.Ir.Kinds.Of(et) == Il2Native.IL.Ir.VK.Ref && n.Arg(0).Type is ArrayType && (ask != null ? ask(null, et) : holds.ElementsHold(et)) is { } eh) foreach (var h in eh) set.Add(h);
                        else Slot(et);
                        break;
                    }
                    case Il2Native.IL.Ir.Opc.VarSt:
                    {
                        // (a frame variable whose address is never taken holds only what this body stores into it:
                        // its old value is one of those, a pinned local's hidden root among them)
                        int slot = (int)n.I;
                        var vt = body.Var(slot).Type;
                        if (body.Var(slot).Kind == Il2Native.IL.Ir.VK.Ref && (varStores ??= VarStores(body)).TryGetValue(slot, out var stored))
                            foreach (var t in stored) Add(t, Il2Native.IL.Ir.VK.Ref);
                        else Slot(vt);
                        break;
                    }
                    // (lowering releases a slot's old value only for a counted value stored: a reference, a struct with
                    // references; InitObj clears the struct type it names)
                    case Il2Native.IL.Ir.Opc.StInd when n.ArgCount > 1 && n.Arg(1) is { IsNull: false } sv:
                    {
                        // (the old value is of the slot's type: the address's, else the instruction's, else anything)
                        var slotType = n.Arg(0).Type is ByRefType br ? br.ParameterType : n.X as TypeDesc;
                        if (sv.Kind == Il2Native.IL.Ir.VK.Ref) Add(slotType is { IsValueType: false } ? slotType : obj, Il2Native.IL.Ir.VK.Ref);
                        else if (sv.Kind == Il2Native.IL.Ir.VK.Struct) Slot(slotType ?? sv.Type);
                    }
                        break;
                    case Il2Native.IL.Ir.Opc.InitObj: Slot(n.X as TypeDesc); break;
                    // (CpBlk and InitBlk lower to memory.copy and memory.fill: no count, nothing released)
                    // (Rt.ReleaseElements<T>(addr, count): T's at an address, the elements' type itself)
                    case Il2Native.IL.Ir.Opc.Call when n.X is MethodDesc rm && rm.GetName() == "ReleaseElements" && IsRt(rm) && rm.HasInstantiation: Slot(rm.Instantiation[0]); break;
                    // (the runtime's own code releasing a parameter by hand, Rt.Release(p): that one is the method's)
                    case Il2Native.IL.Ir.Opc.Call when n.X is MethodDesc pm && pm.GetName() == "Release" && IsRt(pm) && n.ArgCount == 1 && n.Arg(0) is var pa && (pa.Op == Il2Native.IL.Ir.Opc.Arg || IsForward(pa) && pa.Arg(0).Op == Il2Native.IL.Ir.Opc.Arg):
                        Add(pa.Type, Il2Native.IL.Ir.VK.Ref); break;
                }
            }
        }
    }

    /// <summary>The dependents' releases count (a dependent can exist: WeakSlots.LinkDependent or ExchangeDependent
    /// reached in some round, or this is round 0); false: ObjectMarks' [ReleasesDependents] methods release none.</summary>
    public bool DependentsReleased { get; internal set; } = true;

    /// <summary>This round's module is the one encoded (IReachHost.FinalRound). The solve's passes that only shape the encoded module run in it alone: OwnedStores'
    /// cases that read the ownership facts, as Moves' takes do in the plan.</summary>
    public bool FinalRound { get; init; } = true;

    /// <summary>The released types of every method are set (Solver.Solve sets them before the groups); the facts,
    /// whose release effects are made from them once, cannot be solved before.</summary>
    internal bool ReleasedSet { get; set; }

    static bool ReleasesDependents(MethodDesc m) => m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod em && em.HasCustomAttribute("Il2Native.Runtime", "ReleasesDependentsAttribute");

    /// <summary>Rt.Borrow&lt;T&gt;(int): an object from an address (no count of its own).</summary>
    static bool IsBorrow<T>(T n) where T : IIrNode<T> => n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc m && m.GetName() == "Borrow" && IsRt(m);
    static bool IsRt(MethodDesc m) => m.OwningType is MetadataType t && t.GetName() == "Rt" && t.GetNamespace() == "Il2Native.Runtime";

    /// <summary>The check behind the Rt.Release and Rt.ReleaseElements intrinsics' effects (IntrinsicSignatures: none
    /// of their own, because the solve's release nodes cover them): each such call's operand, followed back through
    /// casts, is a counted value of the body whose static type is in its released types, and not an object made from an
    /// address with a type narrower than object (Rt.Borrow&lt;T&gt;, Unsafe.As of an int), which would claim less than
    /// the object may be. Dependents' releases left out by the [ReleasesDependents] rule are exempt. The problems, or
    /// none. Run in every solve with IL2NATIVE_VERIFY=1.</summary>
    public static List<string> ReleaseViolations(FBody body, bool skipDependents, Func<FNode, IEnumerable<TypeDesc>?>? exact = null)
    {
        var bad = new List<string>();
        var types = ReleasedTypes(body, skipDependents, exact: exact).ToHashSet();
        bool dependents = skipDependents && ReleasesDependents(body.Method);
        var obj = body.Method.Context.GetWellKnownType(WellKnownType.Object);
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op != Il2Native.IL.Ir.Opc.Call || n.X is not MethodDesc rm || !IsRt(rm) || rm.GetName() is not ("Release" or "ReleaseElements") || n.ArgCount == 0) continue;
                if (rm.GetName() == "ReleaseElements")
                {
                    // (the elements' type is a type argument: counted or not, it is among the released types when counted)
                    var et = rm.HasInstantiation ? rm.Instantiation[0] : null;
                    if (et == null || et.IsGenericParameter) bad.Add("ReleaseElements without a type");
                    else if (Il2Native.IL.Ir.Kinds.Of(et) is Il2Native.IL.Ir.VK.Ref or Il2Native.IL.Ir.VK.Struct && Il2Native.IL.Ir.Kinds.Counted(et) && !types.Contains(et)) bad.Add($"ReleaseElements<{et}> not among the released types");
                    continue;
                }
                var x = n.Arg(0);
                for (int guard = 0; guard < 16; guard++)
                {
                    if (dependents && IsBorrow(x)) break;
                    if (x.Kind != Il2Native.IL.Ir.VK.Ref) { bad.Add($"{rm.GetName()} of v{x.Id}, not a reference"); break; }
                    var st = x.Type == null ? obj : !x.Type.IsValueType ? x.Type : x.Type.IsNullable ? x.Type.Instantiation[0] : x.Type;
                    if (exact?.Invoke(x) is { } xs ? !xs.All(types.Contains) : !types.Contains(st)) { bad.Add($"{rm.GetName()} of v{x.Id} ({st}) not among the released types"); break; }
                    if (IsBorrow(x) && x.X is MethodDesc bm && bm.HasInstantiation && !bm.Instantiation[0].IsObject) { bad.Add($"{rm.GetName()} of Rt.Borrow<{bm.Instantiation[0]}>: narrower than the object may be"); break; }
                    if (x.Op is Il2Native.IL.Ir.Opc.CastClass or Il2Native.IL.Ir.Opc.IsInst || x.Op == Il2Native.IL.Ir.Opc.Call && x.ArgCount == 1 && x.X is MethodDesc am && am.GetName() == "As" && am.OwningType is MetadataType ut && ut.GetName() == "Unsafe") { x = x.Arg(0); continue; }
                    break;
                }
            }
        return bad;
    }

    internal void AddConstructed(TypeDesc t) => _constructed.Add(t);
    internal void AddSlot(MethodDesc slot) => Slots.Add(slot);

    /// <summary>The reach phase ended: no method or type is added after this, and the ids may be made.</summary>
    internal void EndReach() => _frozen = true;

    /// <summary>The freeze, last in the solve (thread rule): the whole-program answers that were
    /// computed on first use are computed here, so lowering, which runs in parallel, only reads the solution. The per-key
    /// memos (Persistent, WrittenOnlyByOwnCctor, PersistentGetter, Targets by receiver, cones, DestroyTargets) are
    /// ConcurrentDictionary GetOrAdd of a pure function of the key. The
    /// ownership facts (Memory/Owners.cs) are solved here once the type sets are; before them (round 0) they are the top
    /// and cost nothing.</summary>
    /// <summary>The freeze is done: lowering may take the held bodies (and change them in place) from here.</summary>
    internal bool Frozen { get; private set; }

    internal void Freeze()
    {
        _ = Threaded;
        _ = ReflectionSetsFields;
        _ = StoreIdx;
        if (ImmortalRootsOn) _ = ImmortalTypes;
        // (the proven immortal-instance classes: the plan's count elision (ElideCounts), the protos and the threads' lowering ask them from the
        // jobs at once, and the getter publishes its set before it fills it (its proof may ask again); made here, serially, read only after)
        _ = ImmortalInstanceTypes;
        // (the cones' index and the finalizers below each constructed type: whole-program, so here; the per-type answers
        // after them are GetOrAdd memos. The method facts (SolveFacts) stay on first use: they read the intrinsic table,
        // which lowering fills, Signatures.Compute)
        EnsureIndex();
        if (_val == null) PrepareDestroys();
        // (the owners' solve, serial, here so that lowering in parallel only reads: in the encoded round, the only one whose
        // consumers ask for it (OwnedStores' cases, Moves' takes); an earlier round that asks solves on first use, under its lock)
        if (FinalRound || OwnerFacts.KeepLast)
        {
            var of = OwnerFacts.Of(this);
            if (OwnerFacts.KeepLast) OwnerFacts.Last = of;
        }
        // (the thread escape analysis (ThreadEscape.Freeze), here: it reads the bodies the solve holds, and lowering takes a method's
        // body when it lowers it, so made on first use it missed the methods lowered before (an escape it did not see: a plain count where a
        // shared one is needed), and F2's waves, which make it before the first wave, gave another module (the cache job's parallel mode,
        // t282)
        if (Threaded) _ = ThreadEscape;
        Frozen = true;
    }

    bool _ids;

    /// <summary>Dense ids by the objects' identity, not by arrival; made when first asked for, so a build that
    /// reads no fact does not pay for the sort.</summary>
    void EnsureIds()
    {
        if (_ids) return;
        if (!_frozen) throw new InvalidOperationException("the solution's ids are asked for before the reach phase ended");
        _ids = true;
        foreach (var m in _arrival.OrderBy(m => StableKey.Of(m), StringComparer.Ordinal)) _methods.Intern(m);
        foreach (var t in _constructed.OrderBy(t => StableKey.Of(t), StringComparer.Ordinal)) _types.Intern(t);
        _constructedCount = _types.Count;
    }

    int _constructedCount;

    /// <summary>The types the program constructs, in stable order: type ids 0 to Count-1 (a type id past them is a
    /// declared type a Cone names).</summary>
    public IReadOnlyList<TypeDesc> Constructed => Types.Items.Take(_constructedCount).ToArray();
    /// <summary>The number of constructed types (type ids below it are constructed).</summary>
    public int ConstructedCount { get { EnsureIds(); return _constructedCount; } }

    /// <summary>The program can start a thread: Rt.SpawnCore is reached. Without it every abstract object is
    /// Local and no atomic is emitted.</summary>
    /// (Threads.SpawnCore in the runtime; IL2NATIVE_NO_THREADS=1, a module for an engine without threads, starts none:
    /// SpawnCore throws there, Rt.NoThreads)
    public bool Threaded => _threaded ??= !Il2Native.IL.Lower.IlCompiler.NoThreads
        && _arrival.Any(m => m.GetName() == "SpawnCore" && m.OwningType is MetadataType t && t.GetName() == "Threads" && t.GetNamespace() == "Il2Native.Runtime");
    bool? _threaded;
    /// <summary>GC.GetGeneration is reached (from any assembly: a call, a delegate, a reflection record): the build records the births
    /// (Boundary/GenTable.cs).</summary>
    public bool AsksGeneration => _arrival.Any(m => m.GetName() == "GetGeneration" && m.OwningType is MetadataType t && t.GetName() == "GC" && t.GetNamespace() == "System");
    /// <summary>A method of this namespace, type and name is reached (Lower/Threads.cs: the features a build is compiled again for).</summary>
    public bool Reaches(string ns, string type, string name) => _arrival.Any(m => m.GetName() == name && m.OwningType is MetadataType t && t.GetName() == type && t.GetNamespace() == ns);

    /// <summary>The method's facts come from the solve (it was reached by the reach phase).</summary>
    public bool Covers(MethodDesc m) => _summaries.ContainsKey(m);
    public int MethodId(MethodDesc m) => Methods.IdOf(m);
    public MethodSummary? Summary(MethodDesc m) => _summaries.GetValueOrDefault(m);

    /// <summary>A dispatch slot's implementations over the constructed types (the dispatch group of 4.5 before receiver
    /// types narrow it), in stable order.</summary>
    public IReadOnlyList<MethodDesc> Targets(MethodDesc slot)
    {
        // (a lowering job asks too (the plan's out keeps): in a job the entry is the job's own, JobLayer)
        if (_targets.TryGet(slot, out var r)) return r;
        return _targets.Put(slot, SlotTargets(slot));
    }

    /// <summary>Targets(slot) made (reads only: the cones, the dispatch, both safe on several threads).</summary>
    MethodDesc[] SlotTargets(MethodDesc slot)
    {
        var set = new HashSet<MethodDesc>();
        // (only the constructed types the slot's owner admits can implement it: its cone)
        foreach (int i in ConeOf(slot.OwningType)) set.UnionWith(CanonDispatch.Impls(_host, _all![i], slot));
        return set.OrderBy(m => StableKey.Of(m), StringComparer.Ordinal).ToArray();
    }

    /// <summary>The calls' slots and receivers' targets made on every core before a serial walk asks them (the type sets' setup):
    /// Targets(slot, receiver)'s memo is concurrent; Targets(slot)'s is not, so those are made into an array on every core and kept
    /// in the list's order after. The same answers the walk would make one by one.</summary>
    internal void WarmTargets(IReadOnlyList<(MethodDesc Slot, TypeDesc? Receiver)> calls)
    {
        var slots = new List<MethodDesc>();
        var seen = new HashSet<MethodDesc>();
        var narrowed = new List<(MethodDesc, TypeDesc)>();
        foreach (var (slot, recv) in calls)
        {
            if (WholeSlot(slot, recv)) { if (!_targets.ContainsKey(slot) && seen.Add(slot)) slots.Add(slot); }
            else narrowed.Add((slot, recv!));
        }
        var made = new MethodDesc[slots.Count][];
        Il2Native.IL.Ir.Work.Each(slots.Count, k => made[k] = SlotTargets(slots[k]), per: 8);
        for (int k = 0; k < slots.Count; k++) _targets.TryAdd(slots[k], made[k]);
        Il2Native.IL.Ir.Work.Each(narrowed.Count, k => Targets(narrowed[k].Item1, narrowed[k].Item2), per: 8);
    }

    /// <summary>A receiver's static type that says nothing more than the slot's owner: Targets(slot, receiver) is Targets(slot).</summary>
    static bool WholeSlot(MethodDesc slot, TypeDesc? receiver) => receiver == null || receiver.IsObject || receiver == slot.OwningType || receiver.IsGenericParameter
        || receiver.IsValueType || receiver.IsPointer || receiver.IsByRef || receiver.IsCanonicalSubtype(CanonicalFormKind.Any);

    readonly System.Collections.Concurrent.ConcurrentDictionary<(MethodDesc, TypeDesc), MethodDesc[]> _targetsByReceiver = new();

    /// <summary>A virtual or interface call's targets: the slot's implementations over the constructed types its
    /// receiver's static type admits (all the slot's targets when the receiver's type says nothing more).</summary>
    public IReadOnlyList<MethodDesc> Targets(MethodDesc slot, TypeDesc? receiver)
    {
        if (WholeSlot(slot, receiver)) return Targets(slot);
        if (_targetsByReceiver.TryGetValue((slot, receiver), out var r)) return r;
        var set = new HashSet<MethodDesc>();
        foreach (int i in ConeOf(receiver)) set.UnionWith(CanonDispatch.Impls(_host, _all![i], slot));
        r = set.OrderBy(m => StableKey.Of(m), StringComparer.Ordinal).ToArray();
        return _targetsByReceiver.GetOrAdd((slot, receiver), r);
    }

    /// <summary>A call's possible targets: the method itself for a direct call, else the slot's targets over the call's
    /// receiver types.</summary>
    public IReadOnlyList<MethodDesc> CallTargets<T>(T call) where T : IIrNode<T>
    {
        if (call.X is not MethodDesc m) return [];
        if (call.Op == Opc.NewObj || (CallKind)call.Sub == CallKind.Direct) return [m];
        var rt = ReceiverTypes(call);
        if (rt.Saturated) return Targets(m);
        var set = new HashSet<MethodDesc>();
        foreach (int t in rt.Types.Items) set.UnionWith(CanonDispatch.Impls(_host, Types[t], m));
        return set.OrderBy(x => StableKey.Of(x), StringComparer.Ordinal).ToArray();
    }

    /// <summary>The classes a virtual or interface call's receiver may be of and the method each runs, for a guarded devirtualization
    /// (Ir/GuardedDevirt.cs): from the receiver's solved types where they are known, else the constructed types its static type admits;
    /// null when there are more than <paramref name="max"/>, the set saturated, or a type has no implementation. A guess only: types
    /// constructed later are the caller's fallback.</summary>
    public IReadOnlyList<(TypeDesc Type, MethodDesc Impl)>? GuardTargets<T>(MethodDesc caller, T call, int max) where T : IIrNode<T>
    {
        if (call.Op != Il2Native.IL.Ir.Opc.Call || call.X is not MethodDesc m || (CallKind)call.Sub == CallKind.Direct || call.ArgCount == 0) return null;
        List<TypeDesc> types;
        if (ExactTypes(caller, call.Arg(0)) is { } exact) types = exact.ToList();
        else
        {
            var rt = ReceiverTypes(call);
            if (rt.Saturated) return null;
            types = rt.Types.Items.ToArray().Select(i => Types[i]).ToList();
        }
        if (types.Count == 0 || types.Count > max) return null;
        var r = new List<(TypeDesc, MethodDesc)>();
        foreach (var t in types)
        {
            if (_host.Resolve(t, m) is not { } impl) return null;
            r.Add((t, impl));
        }
        return r;
    }

    /// <summary>The method a call of `slot` on an object of exactly type `t` runs (Ir/GuardedDevirt.cs's second call on the same receiver).</summary>
    public MethodDesc? GuardImpl(TypeDesc t, MethodDesc slot) => _host.Resolve(t, slot);

    /// <summary>A virtual or interface call's receiver types: the one type of an object made right there, else
    /// the constructed types the receiver's static type admits, saturated to Cone(declared) past the cap.</summary>
    public TypeSet ReceiverTypes<T>(T call) where T : IIrNode<T>
    {
        if (call.X is not MethodDesc m || call.ArgCount == 0) return TypeSet.Empty;
        var recv = call.Arg(0);
        if (recv.Op == Opc.NewObj && recv.X is MethodDesc ctor && Types.IdOf(ctor.OwningType) is int id and >= 0) return new TypeSet(Pool.Of(id), -1);
        var declared = recv.Type is { IsValueType: false } rtype ? rtype : m.OwningType;
        // (a canonical form admits every type, as object does: ConeOf)
        if (declared.IsCanonicalSubtype(CanonicalFormKind.Any)) declared = declared.Context.GetWellKnownType(WellKnownType.Object);
        // (a lowering job asks too (the owners' flow's call targets): there the shared type table is only read, and a declared type it
        // lacks names no id: no reader of a saturated set names its cone's type, only that it saturated)
        int cone = JobLayer.InJob ? Types.IdOf(declared) : Types.Intern(declared);
        if (cone < 0) cone = int.MaxValue;
        var ids = new List<int>();
        for (int i = 0; i < _constructed.Count; i++)
        {
            var t = _constructed[i];
            if (!t.CanCastTo(declared)) continue;
            ids.Add(Types.IdOf(t));
            if (ids.Count > TypeSet.Cap) return TypeSet.ConeOf(cone);
        }
        return new TypeSet(Pool.Of(ids), -1);
    }

    /// <summary>The solved facts of a method. For a method outside the solution: the top (it may write anything,
    /// throw, return, observe lifetimes; no signature).</summary>
    public MethodFacts Facts(MethodDesc m)
    {
        int id = Methods.IdOf(m);
        if (id < 0) return Unknown;
        SolveFacts();
        return _facts![id];
    }

    static readonly MethodFacts Unknown = new() { Mods = KeySet.All, ReleaseEffects = KeySet.All, NotFresh = Escape.Unknown, MayReturn = true, MayThrow = true, ObservesLifetime = true };

    /// <summary>Effects of an intrinsic call (its body is the compiler's own): the table of Memory/IntrinsicSignatures.cs, from
    /// the first solve of the process on (it was set by the first Signatures.Compute, so a process's first compile solved its facts
    /// with any key for every intrinsic and the compiles after it with the table: the module depended on what the process compiled
    /// before).</summary>
    public static KeySet IntrinsicEffects(ProgramSolution s, MethodDesc caller, MethodDesc m) => Signatures.IntrinsicEffects(s, caller, m);
    /// <summary>The effects a method declares ([Il2Native.Runtime.DeclaredEffects]: the heap's entry points), from
    /// Memory/IntrinsicSignatures.cs; null: solve its body.</summary>
    public static KeySet? DeclaredEffects(ProgramSolution s, MethodDesc m) => IntrinsicSignatures.DeclaredEffects(s, m);

    /// <summary>Mods, release effects, throw/return and lifetime observation over the call graph: Tarjan's strongly
    /// connected components, callees first, each component joined to its fixed point.</summary>
    // (the solve in a method of its own: its closures are made at its entry, and SolveFacts is asked by every Facts query)
    void SolveFacts()
    {
        if (_facts != null) return;
        SolveFactsNow();
    }

    void SolveFactsNow()
    {
        JobLayer.AssertShared("the method facts (made in the freeze stage)");
        if (!_frozen) throw new InvalidOperationException("the solution is asked for facts before the reach phase ended");
        if (!ReleasedSet) throw new InvalidOperationException("the solution is asked for facts before its released types are set");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int n = Methods.Count;
        // (3.6: a release runs the destroys of the value's types, the finalizers below them and the marks' hooks. Each
        // distinct set of such targets is one node of the graph (a release node, ids from n), so a method's releases
        // are a few edges to release nodes and each set's effects are joined once)
        var setIds = new Dictionary<int[], int>(new BodyFlow.KeysComparer());
        var sets = new List<int[]>();
        var setOfType = new Dictionary<TypeDesc, int>();
        int SetOf(TypeDesc t)
        {
            if (setOfType.TryGetValue(t, out int id)) return id;
            var targets = DestroyTargets(t);
            if (targets.Length == 0) id = -1;
            else
            {
                if (!setIds.TryGetValue(targets, out id)) { id = sets.Count; setIds[targets] = id; sets.Add(targets); }
            }
            setOfType[t] = id;
            return id;
        }
        var relOf = new int[n][];
        var relScratch = new List<int>();
        for (int i = 0; i < n; i++)
        {
            var types = _released.GetValueOrDefault(Methods[i]) ?? [Object];
            relScratch.Clear();
            foreach (var t in types) if (SetOf(t) is int sid and >= 0) relScratch.Add(n + sid);
            // (sorted, each once)
            relScratch.Sort();
            int w = 0;
            for (int r = 0; r < relScratch.Count; r++) if (w == 0 || relScratch[r] != relScratch[w - 1]) relScratch[w++] = relScratch[r];
            int[] ra = w == 0 ? [] : new int[w];
            relScratch.CopyTo(0, ra, 0, w);
            relOf[i] = ra;
        }
        long tRelease = clock.ElapsedMilliseconds;
        int total = n + sets.Count;
        var facts = new MethodFacts[total];
        var succ = new List<int>[total];
        // (the return-path successors: callee id, and whether its whole Mods count, it is called inside a try or is a
        // static constructor, or only its return-path ones)
        var rsucc = new List<(int Callee, bool Full)>[n];
        var retExtra = _retExtra = new KeySet?[n];
        var local = new KeySet[n];
        var rel = new int[total][];
        for (int i = 0; i < n; i++)
        {
            var m = Methods[i];
            var s = _summaries[m];
            var f = new MethodFacts { MayReturn = s.MayReturn, MayThrow = s.MayThrow, ObservesLifetime = s.ObservesLifetime };
            var keys = new List<int>();
            bool wild = s.WildStores || s.CallsUnknown;
            foreach (var k in s.Stores) if (k.Kind != KeyKind.Var) keys.Add(Keys.Intern(k));
            foreach (var im in s.Intrinsics)
            {
                // (one that writes only through a known address here: its keys are among the stores)
                if (s.IntrinsicsByAddress.Contains(im)) continue;
                var e = IntrinsicEffects(this, m, im); wild |= e.Wild; foreach (int k in e.Keys.Items) keys.Add(k);
            }
            var callees = new List<int>();
            foreach (var c in s.Calls) Callee(c, callees, keys, ref wild, f);
            // (a virtual call's targets over its receiver's type set, when the type sets know it)
            foreach (var (slot, recv, nid) in s.SlotCalls) foreach (var c in (nid >= 0 ? CallTargetsOf(m, nid) : null) ?? Targets(slot, recv)) Callee(c, callees, keys, ref wild, f);
            // (the static constructors a use in the body may start run inside it: their effects are the method's)
            foreach (var t in s.Initializes) if (t.GetStaticConstructor() is { } cctor) Callee(cctor, callees, keys, ref wild, f);
            f.Mods = wild ? KeySet.All : new KeySet(Pool.Of(keys), false);
            local[i] = f.Mods;
            {
                var inTry = _inTry.GetValueOrDefault(m);
                var rs = new List<(int, bool)>();
                void Ret(MethodDesc c, bool full)
                {
                    int j = Methods.IdOf(c);
                    if (j < 0) return; // (outside the solution: already Wild above)
                    if (!full && _summaries[c] is { MayReturn: false } && DeclaredEffects(this, c) == null) return; // (it only throws)
                    // (a clear of arrays whose elements hold no count, at every call of it here: their elements only)
                    if (!full && ElementsClearedIn(m, c) is { } ek) { retExtra[i] = Join(retExtra[i] ?? KeySet.Empty, ek); return; }
                    rs.Add((j, full));
                }
                foreach (var c in s.Calls) Ret(c, inTry == null || inTry.Contains(c));
                foreach (var (slot, recv, nid) in s.SlotCalls) { bool full = inTry == null || inTry.Contains(slot); foreach (var c in (nid >= 0 ? CallTargetsOf(m, nid) : null) ?? Targets(slot, recv)) Ret(c, full); }
                // (a static constructor started outside every try: if it throws, the method leaves by the exception)
                foreach (var t in s.Initializes) if (t.GetStaticConstructor() is { } cctor) Ret(cctor, inTry == null || inTry.Contains(cctor));
                rsucc[i] = rs;
            }
            // (the Mods of the destroys its releases can run, joined below from its release nodes)
            f.ReleaseEffects = KeySet.Empty;
            f.Signature = OwnershipSignature.Bottom(m);
            facts[i] = f;
            succ[i] = callees.Distinct().ToList();
            rel[i] = relOf[i];
            // (declared effects: its body is not solved; it may throw a fresh exception, releases nothing)
            if (DeclaredEffects(this, m) is { } declared) { f.Mods = declared; f.ReleaseEffects = KeySet.Empty; f.MayThrow = true; f.ObservesLifetime = false; succ[i] = []; rel[i] = []; local[i] = declared; rsucc[i] = []; }
        }
        for (int k = 0; k < sets.Count; k++)
        {
            // (a target outside the solution: anything)
            var targets = sets[k];
            facts[n + k] = new MethodFacts { Mods = KeySet.Empty, ReleaseEffects = targets[0] < 0 ? KeySet.All : KeySet.Empty };
            succ[n + k] = [];
            rel[n + k] = targets[0] < 0 ? targets[1..] : targets;
        }
        // (the readers of each node: its callers (succ) and the nodes that release into it (rel). The dependencies are calls, static
        // constructors and release targets (a finalizer's releases can reach back): a worklist over the shared call graph's components,
        // CallGraph.Propagate, gives their least fixed point; a release node runs in the last component of its targets)
        var readers = new List<int>?[total];
        void Reads(int i, int j) { (readers[j] ??= []).Add(i); }
        for (int i = 0; i < total; i++) { foreach (int j in succ[i]) Reads(i, j); foreach (int j in rel[i]) Reads(i, j); }
        var graph = CallGraph;
        var nodeComp = new int[sets.Count];
        for (int k = 0; k < sets.Count; k++) { int c = 0; foreach (int j in rel[n + k]) if (j < n) c = Math.Max(c, graph.ComponentOf[j]); nodeComp[k] = c; }
        long tGraph = clock.ElapsedMilliseconds;
        bool Step(int i)
        {
            bool changed = false;
            var f = facts[i];
            foreach (int j in succ[i])
            {
                var g = facts[j];
                var mods = Join(Join(f.Mods, g.Mods), g.ReleaseEffects);
                bool thr = f.MayThrow | g.MayThrow, obs = f.ObservesLifetime | g.ObservesLifetime;
                if (mods != f.Mods || thr != f.MayThrow || obs != f.ObservesLifetime) { f.Mods = mods; f.MayThrow = thr; f.ObservesLifetime = obs; changed = true; }
            }
            if (f.ReleaseEffects.Wild) return changed;
            foreach (int j in rel[i])
            {
                var g = facts[j];
                var re = Join(Join(f.ReleaseEffects, g.Mods), g.ReleaseEffects);
                if (re != f.ReleaseEffects) { f.ReleaseEffects = re; changed = true; }
                if (re.Wild) break;
            }
            return changed;
        }
        graph.Propagate(total, Step, i => (IEnumerable<int>?)readers[i] ?? [], i => nodeComp[i - n]);
        _rsucc = rsucc;
        _local = local;
        FactsTime = (tRelease, tGraph - tRelease, clock.ElapsedMilliseconds - tGraph, sets.Count);
        _facts = facts;
    }

    /// <summary>The ownership signatures are in the facts (Signatures.Compute ran): the return-path releases can leave
    /// out the parameters a method only borrows. Set by the compiler after Signatures.Compute.</summary>
    public bool SignaturesComputed { get; set; }

    /// <summary>The return-path Mods (<see cref="ReturnMods"/>), solved when first asked for, after the Mods and release
    /// effects: the same call graph, callees first. A release on a returning run counts unless it is of a parameter (or
    /// a cast of one) whose convention is Lend: the caller holds such an object for the whole call, so its release in
    /// the callee frees nothing (with the signatures not computed, every parameter counts).</summary>
    void SolveReturnMods()
    {
        if (_returnMods != null) return;
        JobLayer.AssertShared("the return-path Mods (made in the freeze stage)");
        SolveFacts();
        int n = Methods.Count;
        var facts = _facts!;
        var rsucc = _rsucc!;
        var rmods = new KeySet[n];
        for (int i = 0; i < n; i++)
        {
            var m = Methods[i];
            rmods[i] = _local![i];
            if (_retExtra![i] is { } extra) rmods[i] = Join(rmods[i], extra);
            if (DeclaredEffects(this, m) != null) continue;
            var types = _releasedReturning.GetValueOrDefault(m);
            if (types == null) { rmods[i] = Join(rmods[i], DestroyEffects(Object)); continue; }
            var sig = SignaturesComputed ? facts[i].Signature : null;
            foreach (var (t, arg, stat, getter) in types)
            {
                if (arg >= 0 && sig != null && arg < sig.Params.Length && sig.Params[arg] == ParamConv.Lend) continue;
                if (stat != null && Persistent(stat)) continue;
                if (getter != null && PersistentGetter(getter)) continue;
                rmods[i] = Join(rmods[i], DestroyEffects(t));
                if (rmods[i].Wild) break;
            }
        }
        // (a return-path edge reads the callee's return-path Mods; one inside a try reads its solved facts, which are final: no
        // dependency. A worklist over the shared call graph's components, CallGraph.Propagate: the least fixed point)
        var readers = new List<int>?[n];
        for (int i = 0; i < n; i++) foreach (var (j, full) in rsucc[i]) if (!full) (readers[j] ??= []).Add(i);
        bool Step(int i)
        {
            if (rmods[i].Wild) return false;
            bool changed = false;
            foreach (var (j, full) in rsucc[i])
            {
                // (a callee called inside a try: its whole Mods and release effects; else what it does on
                // its returning runs, its own releases there included)
                var x = full ? Join(Join(rmods[i], facts[j].Mods), facts[j].ReleaseEffects) : Join(rmods[i], rmods[j]);
                if (x != rmods[i]) { rmods[i] = x; changed = true; }
                if (x.Wild) break;
            }
            return changed;
        }
        CallGraph.Propagate(n, Step, i => (IEnumerable<int>?)readers[i] ?? []);
        _returnMods = rmods;
    }

    // ------------------------------------------------------------------ 3.6: destroy effects per type

    TypeDesc Object => _object ??= (_arrival.Count > 0 ? _arrival[0].Context : _constructed[0].Context).GetWellKnownType(WellKnownType.Object);
    TypeDesc? _object;
    List<TypeDesc>? _carriers;
    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, int[]> _destroyTargets = new();
    int _onDestroy = -2, _onFinalize = -2;
    /// <summary>FinalizerThread.Enter and Leave (-1 outside the solution), which every finalizer runs between (Lower/Finalizers.cs).</summary>
    int[] _finThread = [];
    internal string DestroyReport => $"{_carriers?.Count} constructed types can run a finalizer at their destroy; weak marks {(_onDestroy == -2 ? "not reached" : _onDestroy < 0 || _onFinalize < 0 ? "reached, their hooks outside the solution (anything)" : "reached")}";

    /// <summary>What a release of a value of a static type can write: the Mods and release effects of the
    /// finalizers its destroy can run (the value's own types' and those below them through counted fields and
    /// elements, over the constructed types) and, once a weak mark can be set (ObjectMarks.SetAt reached), of
    /// ObjectMarks.OnDestroy (every destroy) and OnFinalize (a finalizable one). Freeing writes no live object's field,
    /// so a type with none of these has no effect. Anything when one of them is outside the solution.</summary>
    /// <summary>IL2NATIVE_MEM_WHY=text (diagnosis): for the methods whose name contains it, why their Mods are Wild: the
    /// shortest chain of calls, static constructors and release targets to a method that is Wild by itself, and that
    /// method's own reason.</summary>
    internal string WhyWild(MethodDesc root)
    {
        if (!Facts(root).Mods.Wild) return "not Wild";
        var reach = (_released.GetValueOrDefault(root) ?? [Object]).Where(t => DestroyTargets(t).Any(j => j != _onDestroy && j != _onFinalize)).Select(t => t.ToString()).ToList();
        if (reach.Count > 0) Console.Error.WriteLine("mem: why: released types of " + root + " whose destroy can run a finalizer: " + string.Join(", ", reach));
        var parent = new Dictionary<MethodDesc, MethodDesc?> { [root] = null };
        var q = new Queue<MethodDesc>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var m = q.Dequeue();
            string? why = null;
            var dcl = DeclaredEffects(this, m);
            if (dcl is { Wild: false }) continue;
            _summaries.TryGetValue(m, out var s);
            if (dcl != null) why = "declared Wild";
            else if (s == null) why = "outside the solution";
            else if (s.WildStores) why = "a store through a raw address";
            else if (s.CallsUnknown) why = "an indirect call (calli, a delegate's Invoke)";
            else foreach (var im in s.Intrinsics) if (IntrinsicEffects(this, m, im).Wild) { why = "the intrinsic " + im; break; }
            if (why == null) foreach (var c in s!.Calls) if (MethodId(c) < 0 && DeclaredImport(this, c) == null) { why = "a call outside the solution: " + c; break; }
            if (why != null)
            {
                var chain = new List<string>();
                for (MethodDesc? x = m; x != null; x = parent[x]) chain.Add(x.ToString()!);
                chain.Reverse();
                return why + ": " + string.Join(" -> ", chain);
            }
            var next = s!.Calls.Concat(s.SlotCalls.SelectMany(x => (x.NodeId >= 0 ? CallTargetsOf(m, x.NodeId) : null) ?? Targets(x.Slot, x.Receiver))).Concat(s.Initializes.Select(t => t.GetStaticConstructor()).Where(c => c != null)!).ToList();
            foreach (var c in next) if (c != null && MethodId(c) >= 0 && Facts(c).Mods.Wild | Facts(c).ReleaseEffects.Wild && parent.TryAdd(c, m)) q.Enqueue(c);
            if (_released.GetValueOrDefault(m) is var types)
                foreach (var t in types ?? [Object]) foreach (int j in DestroyTargets(t)) if (j >= 0 && parent.TryAdd(Methods[j], m)) q.Enqueue(Methods[j]);
        }
        return "no Wild cause found";
    }

    /// <summary>IL2NATIVE_MEM_FACTS_DUMP=file: every method's solved facts, one line each in method id order, appended per
    /// solve (to compare two builds of the solver: the solution must not change).</summary>
    internal void DumpFacts(string file)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# solve of ").Append(Methods.Count).Append(" methods\n");
        string Keys(KeySet k) => k.Wild ? "*" : string.Join(",", k.Keys.Items.ToArray().Select(i => this.Keys[i].ToString()).OrderBy(x => x, StringComparer.Ordinal));
        for (int i = 0; i < Methods.Count; i++)
        {
            var f = Facts(Methods[i]);
            sb.Append(StableKey.Of(Methods[i])).Append('\t').Append(Keys(f.Mods)).Append('\t').Append(Keys(f.ReleaseEffects)).Append('\t').Append(f.MayThrow ? 'T' : '-').Append(f.ObservesLifetime ? 'O' : '-').Append('\n');
        }
        System.IO.File.AppendAllText(file, sb.ToString());
    }

    /// <summary>IL2NATIVE_DESTROY_TRACE=1: why a destroy's effects are Wild.</summary>
    static readonly bool s_destroyTrace = Environment.GetEnvironmentVariable("IL2NATIVE_DESTROY_TRACE") == "1";

    public KeySet DestroyEffects(TypeDesc? t)
    {
        SolveFacts();
        var e = KeySet.Empty;
        foreach (int j in DestroyTargets(t ?? Object))
        {
            if (j < 0) { if (s_destroyTrace) Console.Error.WriteLine($"mem: destroy of {t}: a target outside the solution (targets {string.Join(",", DestroyTargets(t ?? Object))}; marks {_onDestroy}/{_onFinalize}; finalizers {string.Join(",", _finIds!)})"); return KeySet.All; }
            e = e.Join(_facts![j].Mods, Pool).Join(_facts[j].ReleaseEffects, Pool);
            if (e.Wild) { if (s_destroyTrace) Console.Error.WriteLine($"mem: destroy of {t}: Wild by {Methods[j]} (Mods {(_facts[j].Mods.Wild ? "Wild" : "known")}, release effects {(_facts[j].ReleaseEffects.Wild ? "Wild" : "known")})"); break; }
        }
        return e;
    }

    /// <summary>Whether a value of static type t can be an object whose own type has a finalizer (a constructed type
    /// t admits that has one): its last release runs that finalizer inline (SPEC 5.4).</summary>
    public bool MayBeFinalizable(TypeDesc t)
    {
        if (t.IsValueType || t.IsPointer || t.IsByRef) return false;
        EnsureIndex();
        foreach (int i in ConeOf(t)) if (FinalizerOf(_all![i]) != null) return true;
        return false;
    }

    static MethodDesc? FinalizerOf(TypeDesc x) =>
        x is DefType { IsValueType: false, IsInterface: false } && !x.IsArray && !x.IsString && !x.IsObject ? x.GetFinalizer() : null;

    /// <summary>The method ids a destroy of a value of the type can run, sorted; -1 for one outside the solution.</summary>
    public int[] DestroyTargets(TypeDesc t)
    {
        if (_destroyTargets.TryGetValue(t, out var r)) return r;
        if (_val == null) PrepareDestroys();
        var bits = Below(t);
        var set = new SortedSet<int>();
        for (int i = 0; i < _finIds!.Length; i++) if ((bits[i >> 6] & (1UL << (i & 63))) != 0) set.Add(_finIds[i]);
        if (set.Count > 0) foreach (int j in _finThread) set.Add(j);
        if (_onDestroy != -2)
        {
            set.Add(_onDestroy);
            if (set.Count > 1 || set.Contains(-1)) set.Add(_onFinalize);
        }
        return _destroyTargets.GetOrAdd(t, [.. set]);
    }

    // The finalizers below each type, as bit sets over the program's finalizers (bit i is _finIds[i]): _val per
    // constructed type (index in _all), a least fixed point; Below(t) for any static type, cached once the point is
    // reached. Cones (the constructed types a static type admits) come from an index of base classes for a class, the
    // whole set for object, CanCastTo for the rest (interfaces, arrays).
    int[]? _finIds;
    int _words;
    ulong[][]? _val;
    TypeDesc[]? _all;
    Dictionary<TypeDesc, List<int>>? _byBase;
    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, int[]> _cones = new();
    Il2Native.IL.Lower.DispatchIndex? _coneIndex;
    List<TypeDesc>? _allList;
    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, ulong[]> _below = new();
    bool _belowFinal;

    /// <summary>The constructed types (indices in _all) a static type admits.</summary>
    int[] ConeOf(TypeDesc t)
    {
        if (_cones.TryGetValue(t, out var r)) return r;
        EnsureIndex();
        // (a canonical form stands for every instantiation its shared code runs for, and no constructed type is canonical, so
        // the filters below would give it an empty cone: __Canon, __UniversalCanon (a value type to the type system) and any
        // type whose instantiation holds one, List<__Canon> or IEnumerable<__UniversalCanon>, admit every type, as object
        // does)
        if (t.IsObject || t.IsCanonicalSubtype(CanonicalFormKind.Any)) r = Enumerable.Range(0, _all!.Length).ToArray();
        // (a generic delegate type can be variant: CanCastTo below)
        else if (t is DefType { IsInterface: false } && !t.IsArray && !(t.IsDelegate && t.HasInstantiation)) r = _byBase!.TryGetValue(t, out var l) ? [.. l] : [];
        else
        {
            // (an interface, an array, a variant delegate: the types whose base types or interfaces include the owner's definition
            // are the candidates, DispatchIndex; each is asked the cast itself)
            // (read only: the index was completed with the list, EnsureIndex; ConeOf is asked from the lowering jobs at once)
            r = _coneIndex!.CastsAmong(_allList!, t).Where(i => _all![i].CanCastTo(t)).ToArray();
        }
        UniversalConeHook(t, ref r);
        return _cones.GetOrAdd(t, r);
    }

    /// <summary>The finalizers a destroy of a value of static type t can reach: a reference's, those of every constructed
    /// type it admits; a struct's, its counted fields'.</summary>
    ulong[] Below(TypeDesc t)
    {
        if (_belowFinal && _below.TryGetValue(t, out var known)) return known;
        var acc = new ulong[_words];
        BelowInto(t, acc, []);
        return _belowFinal ? _below.GetOrAdd(t, acc) : acc;
    }

    void BelowInto(TypeDesc t, ulong[] acc, HashSet<TypeDesc> seen)
    {
        if (!seen.Add(t)) return;
        if (t.IsValueType)
        {
            if (t is DefType dt && Il2Native.IL.Ir.Kinds.Counted(t))
                foreach (var f in dt.GetFields()) if (!f.IsStatic && Il2Native.IL.Ir.Kinds.Counted(f.FieldType)) BelowInto(f.FieldType, acc, seen);
            return;
        }
        if (t.IsPointer || t.IsByRef || t.IsFunctionPointer) return;
        if (_belowFinal && _below.TryGetValue(t, out var k)) { for (int w = 0; w < _words; w++) acc[w] |= k[w]; return; }
        foreach (int x in ConeOf(t)) { var v = _val![x]; for (int w = 0; w < _words; w++) acc[w] |= v[w]; }
    }

    /// <summary>The constructed types in id order, and the index of their base classes (for the cones).</summary>
    void EnsureIndex()
    {
        if (_all != null) return;
        TypeDesc[] all = [.. Constructed];
        var byBase = new Dictionary<TypeDesc, List<int>>();
        for (int i = 0; i < all.Length; i++)
            for (var b = all[i]; b != null; b = b.BaseType)
            {
                if (!byBase.TryGetValue(b, out var l)) byBase[b] = l = [];
                l.Add(i);
            }
        _byBase = byBase;
        _coneIndex = new Il2Native.IL.Lower.DispatchIndex(_host.DispatchDefs);
        _allList = [.. all];
        // (every type indexed here, before anything reads it: the cones of the jobs only read the index, DispatchIndex.CastsAmong. It
        // used to index on the first ask and memo per owner, writes from the jobs to tables no lock guards)
        _coneIndex.Complete(_allList);
        // (last: the index is complete once _all is set, which is what the check above reads)
        _all = all;
    }

    /// <summary>Per constructed type, the finalizers its destroy can run: its own, and those of what its counted fields
    /// and elements can hold (a least fixed point over the constructed types).</summary>
    void PrepareDestroys()
    {
        bool IsMarks(MethodDesc m, string name) => m.GetName() == name && m.OwningType is MetadataType mt && mt.GetName() == "ObjectMarks" && mt.GetNamespace() == "Il2Native.Runtime";
        if (Methods.Items.Any(m => IsMarks(m, "SetAt")))
        {
            // (Lower/Finalizers.cs: every destroy calls OnDestroy once a mark can be set, a finalizable one OnFinalize)
            _onDestroy = Methods.Items.FirstOrDefault(m => IsMarks(m, "OnDestroy")) is { } od ? MethodId(od) : -1;
            _onFinalize = Methods.Items.FirstOrDefault(m => IsMarks(m, "OnFinalize")) is { } of ? MethodId(of) : -1;
        }
        if (Methods.Items.Any(m => m.OwningType is MetadataType ft && ft.GetName() == "FinalizerThread" && ft.GetNamespace() == "Il2Native.Runtime"))
            _finThread = [.. new[] { "Enter", "Leave" }.Select(n => Methods.Items.FirstOrDefault(m => m.GetName() == n && m.OwningType is MetadataType ft && ft.GetName() == "FinalizerThread" && ft.GetNamespace() == "Il2Native.Runtime") is { } fm ? MethodId(fm) : -1)];
        EnsureIndex();
        var all = _all!;
        var own = new int[all.Length];
        var ids = new SortedSet<int>();
        for (int i = 0; i < all.Length; i++)
        {
            own[i] = FinalizerOf(all[i]) is { } fin ? (MethodId(fin) is int id and >= 0 ? id : -1) : -2;
            if (own[i] != -2) ids.Add(own[i]);
        }
        _finIds = [.. ids];
        _words = Math.Max(1, (_finIds.Length + 63) / 64);
        var bit = new Dictionary<int, int>();
        for (int i = 0; i < _finIds.Length; i++) bit[_finIds[i]] = i;
        _val = new ulong[all.Length][];
        for (int i = 0; i < all.Length; i++)
        {
            _val[i] = new ulong[_words];
            if (own[i] != -2) { int k = bit[own[i]]; _val[i][k >> 6] |= 1UL << (k & 63); }
        }
        if (_finIds.Length > 0)
        {
            var children = new TypeDesc[all.Length][];
            for (int i = 0; i < all.Length; i++) children[i] = HeldTypes(all[i]).Distinct().ToArray();
            var acc = new ulong[_words];
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int i = 0; i < all.Length; i++)
                {
                    if (children[i].Length == 0) continue;
                    Array.Clear(acc);
                    var seen = new HashSet<TypeDesc>();
                    foreach (var c in children[i]) BelowInto(c, acc, seen);
                    var v = _val[i];
                    for (int w = 0; w < _words; w++)
                    {
                        ulong nv = v[w] | acc[w];
                        if (nv != v[w]) { v[w] = nv; changed = true; }
                    }
                }
            }
        }
        _belowFinal = true;
        if (Environment.GetEnvironmentVariable("IL2NATIVE_DESTROY_WHY") is { Length: > 0 } dw)
        {
            // (diagnosis: for the constructed types whose name contains it, the children that carry finalizers, a few
            // levels down)
            string Fins(ulong[] b) => string.Join(",", Enumerable.Range(0, _finIds.Length).Where(i => (b[i >> 6] & (1UL << (i & 63))) != 0).Take(3).Select(i => Methods[_finIds[i]].OwningType.ToString()));
            void Show(TypeDesc t, int depth, HashSet<TypeDesc> seen)
            {
                if (depth > 4 || !seen.Add(t)) return;
                foreach (var c in HeldTypes(t).Distinct())
                {
                    var b = Below(c);
                    if (b.All(w => w == 0)) continue;
                    Console.Error.WriteLine("mem: destroy why: " + new string(' ', depth * 2) + t + " holds " + c + " -> " + Fins(b));
                    foreach (int x in ConeOf(c).Take(8)) if (_val[x].Any(w => w != 0)) Show(all[x], depth + 1, seen);
                }
            }
            for (int i = 0; i < all.Length; i++) if (all[i].ToString()!.EndsWith(dw, StringComparison.Ordinal)) Show(all[i], 0, []);
        }
        _carriers = Enumerable.Range(0, all.Length).Where(i => _val[i].Any(w => w != 0)).Select(i => all[i]).ToList();
    }

    /// <summary>What a constructed type's destroy can release: its counted children (ChildTypes), with a reference field
    /// of a class, or an array's reference elements, narrowed to the types the type sets say a load of it gives
    /// (FieldHolds, ElementsHold: what was stored into it, or into the slots it may alias), when they are solved and know it. A destroy releases what a load would see:
    /// Exception._data, an IDictionary, is null or a ListDictionaryInternal, not every finalizable type there is.</summary>
    IEnumerable<TypeDesc> HeldTypes(TypeDesc x)
    {
        if (!TypeSetsSolved) { foreach (var c in ChildTypes(x)) yield return c; yield break; }
        if (x is ArrayType at)
        {
            if (!Il2Native.IL.Ir.Kinds.Counted(at.ElementType)) yield break;
            // (an array's elements are of its element type: a store through a covariant view, an object[] that is a
            // string[], is checked against the array's own element type, so the element key's other types, which a store
            // into an aliasing key adds, are never in this array: ElementsHoldExact. A field holds values of its type, as
            // a load of it reads them, ReadKey)
            if (!at.ElementType.IsValueType && ElementsHoldExact(at.ElementType) is { } eh) { foreach (var h in eh) yield return h; }
            else yield return at.ElementType;
            yield break;
        }
        for (var t = x as DefType; t != null; t = t.BaseType)
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic || f.FieldType.IsPointer || f.FieldType.IsByRef || f.FieldType.IsFunctionPointer || f.FieldType.IsGenericParameter || !Il2Native.IL.Ir.Kinds.Counted(f.FieldType)) continue;
                if (!f.FieldType.IsValueType && FieldHolds(f) is { } held) { foreach (var h in held) if (h.CanCastTo(f.FieldType)) yield return h; }
                else yield return f.FieldType;
            }
    }

    /// <summary>A constructed type's counted children: an array's element type, a class's instance fields (its base
    /// types' too).</summary>
    static IEnumerable<TypeDesc> ChildTypes(TypeDesc x)
    {
        if (x is ArrayType at) { if (Il2Native.IL.Ir.Kinds.Counted(at.ElementType)) yield return at.ElementType; yield break; }
        for (var t = x as DefType; t != null; t = t.BaseType)
            foreach (var f in t.GetFields())
                if (!f.IsStatic && !f.FieldType.IsPointer && !f.FieldType.IsByRef && !f.FieldType.IsFunctionPointer && !f.FieldType.IsGenericParameter && Il2Native.IL.Ir.Kinds.Counted(f.FieldType)) yield return f.FieldType;
    }

    /// <summary>The join, with Wild absorbing (a wild set's keys say nothing more).</summary>
    KeySet Join(KeySet a, KeySet b) => a.Wild || b.Wild ? KeySet.All : b.Keys.IsEmpty ? a : a.Join(b, Pool);

    /// <summary>The facts' solve time (IL2NATIVE_MEM_TRACE): release targets, graph, fixed point (ms), release nodes.</summary>
    internal (long Release, long Graph, long Solve, int ReleaseNodes) FactsTime;

    void Callee(MethodDesc c, List<int> callees, List<int> keys, ref bool wild, MethodFacts f)
    {
        int j = Methods.IdOf(c);
        if (j >= 0) { callees.Add(j); return; }
        // (a host import marked [DeclaredEffects]: its declared keys, as a declared method inside the solution has; it may
        // throw a fresh exception, runs no program code and releases nothing.)
        if (DeclaredImport(this, c) is { } declared) { foreach (int k in declared.Keys.Items) keys.Add(k); f.MayThrow = true; return; }
        // (a callee outside the solution: an import, a P/Invoke, a late import, a runtime helper)
        wild = true; f.MayThrow = true; f.ObservesLifetime = true;
    }

    /// <summary>A callee outside the solution that is a host import ([Il2Native.Runtime.Import], no body) marked
    /// [DeclaredEffects]: its declared effects (not Wild); else null.</summary>
    internal static KeySet? DeclaredImport(ProgramSolution solution, MethodDesc c)
    {
        if (c.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em
            || !em.HasCustomAttribute("Il2Native.Runtime", "ImportAttribute")) return null;
        return DeclaredEffects(solution, c) is { Wild: false } d ? d : null;
    }

}

/// <summary>What the solves of one program's compilation share (they share its type system context): whether a dependent
/// handle's setter was ever loaded or imported late.</summary>
sealed class ProgramState
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ProgramState> s_of = new();
    static readonly ProgramState s_none = new();
    public bool DependentsSeen;

    public static ProgramState Of(TypeSystemContext? ctx) { if (ctx == null) return s_none; lock (s_of) return s_of.GetValue(ctx, _ => new ProgramState()); }

    /// <summary>WeakSlots.LinkDependent or ExchangeDependent: the only ways a dependent comes to exist.</summary>
    public static bool IsDependentSetter(MethodDesc m) => m.GetName() is "LinkDependent" or "ExchangeDependent"
        && m.OwningType is MetadataType t && t.GetName() == "WeakSlots" && t.GetNamespace() == "Il2Native.Runtime";
}

/// <summary>A dispatch slot's implementations on an exact type, for the solve. A slot whose owner is canonical (shared code's
/// Base&lt;__Canon&gt;::Hit, IList&lt;__Canon&gt;::Add) is called on objects of exact types that are not canonical (Sub&lt;R3&gt;), and
/// no exact type casts to a canonical form, so the compiler's dispatch (IReachHost.Resolve) finds nothing there: the slot is
/// taken as each of the type's own bases or interfaces with the same canonical form has it (Base&lt;R3&gt;::Hit), as the shared
/// code's vtable or interface call reaches it at run time.</summary>
static class CanonDispatch
{
    public static IEnumerable<MethodDesc> Impls(IReachHost host, TypeDesc x, MethodDesc slot)
    {
        if (host.Resolve(x, slot) is { } impl) return [impl];
        var owner = slot.OwningType;
        if (owner is not InstantiatedType || !owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return [];
        var kind = owner.IsCanonicalSubtype(CanonicalFormKind.Universal) ? CanonicalFormKind.Universal : CanonicalFormKind.Specific;
        var def = owner.GetTypeDefinition();
        var canon = owner.ConvertToCanonForm(kind);
        List<MethodDesc>? r = null;
        void Try(TypeDesc c)
        {
            if (c is not InstantiatedType it || c == owner || c.GetTypeDefinition() != def || c.ConvertToCanonForm(kind) != canon) return;
            var s = c.Context.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), it);
            if (slot.HasInstantiation) s = c.Context.GetInstantiatedMethod(s, slot.Instantiation);
            if (host.Resolve(x, s) is { } m && !(r ??= []).Contains(m)) r.Add(m);
        }
        if (owner.IsInterface) foreach (var i in x.RuntimeInterfaces) Try(i);
        else for (var b = x.BaseType; b != null; b = b.BaseType) Try(b);
        return r ?? (IEnumerable<MethodDesc>)[];
    }
}
