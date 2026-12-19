#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Frozen;
using Il2Native.IL.Ir;
using Il2Native.IL.Reach;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>The whole-program fixed point, step 1's skeleton.
/// <para>Phase 1, reach: from the roots, every method reached is imported (its body kept for lowering) and summarized
/// (Summary.cs); its edges reach more: direct calls, constructors, function pointers, the static constructors a use
/// may start, and dispatch: each called slot over each constructed type (rapid type analysis, the dispatch today's
/// IlCompiler.ResolveDispatch does). Reaching a method only imports it.</para>
/// <para>Phase 2, solve (<see cref="Solve"/>): the program's solution over what was reached: method ids in a stable
/// order, dispatch targets, receiver types, and the may-facts (Mods, release effects, escape, signatures), each solved
/// when first asked for. Every fact only grows and the solution is the least fixed point, so it does not depend on the
/// order of the worklist.</para>
/// <para>Lowering then plans and lowers each method in the order it is reached from main, as before (IlCompiler's
/// lowering phase), taking the body imported here. What lowering reaches that the IR does not show (the runtime's
/// helpers the generated code calls, string's constructors, a type's activation) is imported then: a late import,
/// counted in <see cref="LateImports"/>, and outside the solution (<see cref="ProgramSolution.Covers"/> is false for it:
/// a plan treats such a callee as unknown).</para></summary>
public sealed partial class Solver
{
    /// <summary>A discovery round's light solve (IlCompiler.LightSolve): no site tokens, groups or freeze.</summary>
    public bool Discovery;
    readonly IReachHost _host;
    readonly Dictionary<MethodDesc, ImportedMethod?> _units = new();
    readonly List<MethodDesc> _order = [];
    readonly Queue<MethodDesc> _work = new();
    readonly List<MethodDesc> _slots = [];
    readonly HashSet<MethodDesc> _slotSet = [];
    readonly List<TypeDesc> _constructed = [];
    readonly HashSet<TypeDesc> _constructedSet = [];
    /// <summary>Per slot, how many of _constructed (append-only) it was resolved over (the pairs done are a prefix).</summary>
    readonly Dictionary<MethodDesc, int> _resolvedUpTo = new();
    readonly HashSet<MethodDesc> _taken = [];
    readonly HashSet<TypeDesc> _initialized = [];
    /// <summary>IL2NATIVE_MEM_TRACE=1: the reach phase's counts on stderr.</summary>
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_MEM_TRACE") == "1";

    readonly ResourceStrings? _resources;
    readonly DefinitionSources? _sources;
    readonly ProgramState _state;
    public Solver(IReachHost host, ResourceStrings? resources = null) : this(host, resources, null) { }
    internal Solver(IReachHost host, ResourceStrings? resources, DefinitionSources? sources)
    {
        _host = host;
        _resources = resources;
        _sources = sources;
        _state = host.SolveState ?? new ProgramState();
    }
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    static readonly bool s_heap = Environment.GetEnvironmentVariable("IL2NATIVE_MEM_TRACE_HEAP") == "1";

    /// <summary>Methods lowering imported itself (not reached here).</summary>
    public int LateImports;
    /// <summary>Methods imported here that lowering never took (their import was work for nothing).</summary>
    public int Unused => _units.Count(u => u.Value != null && !_taken.Contains(u.Key));

    // ------------------------------------------------------------------ phase 1: reach

    /// <summary>The methods rooted before the reach began (the entry, the exports, the round before's seeds: what
    /// code outside the IR calls), for the type sets' unknown parameters.</summary>
    readonly List<MethodDesc> _externalRoots = [];
    bool _reaching;

    /// <summary>The method whose summary is being walked (diagnostics).</summary>
    public MethodDesc? Importing;
    /// <summary>A type whose static constructor a method may start: returns true when the hook decided (a preinitialized type's constructor is not reached).</summary>
    public Func<TypeDesc, bool>? OnInitialize;
    readonly HashSet<MethodDesc> _pending = [];

    public void Root(MethodDesc m) => Root(m, false);

    /// <summary>A root whose callers the IR does not show, rooted after Reach has begun (CompileDataflow's seeds the reach did not
    /// find itself): an external root, as one rooted before Reach is.</summary>
    public void RootExternal(MethodDesc m)
    {
        if (_reaching && !_units.ContainsKey(m)) _externalRoots.Add(m);
        Root(m);
    }

    public void Root(MethodDesc m, bool direct)
    {
        if (!_reaching) _externalRoots.Add(m);
        if (_units.ContainsKey(m)) return;
        _units[m] = null;
        _order.Add(m);
        _work.Enqueue(m);
        _pending.Add(m);
    }

    public bool IsReached(MethodDesc m) => _units.ContainsKey(m);

    /// <summary>The summaries of the methods the reach imported, in reach order.</summary>
    public IEnumerable<MethodSummary> ReachedSummaries()
    {
        foreach (var u in _units.Values) if (u?.Summary is { } s) yield return s;
    }

    /// <summary>Runs one(i) for each i, on any thread (CompileDataflow's lowering: the engine's import threads); null: Reach imports
    /// one method at a time.</summary>
    public Action<IReadOnlyList<int>, Action<int>>? ImportBatch;
    readonly Dictionary<MethodDesc, ImportedMethod?> _ready = new();

    /// <summary>Reaches the program from the roots given: imports every method reached, to a fixed point.</summary>
    public void Reach()
    {
        _reaching = true;
        for (; ; )
        {
            while (_work.Count > 0)
            {
                // (the queue's imports at once on several threads (ImportBatch), each taken in its turn as below: an import reads nothing
                // the turns before it change, so the order and the result are the loop's)
                if (ImportBatch != null && _work.Count >= 4 && _ready.Count == 0)
                {
                    var batch = _work.ToArray();
                    var got = new ImportedMethod?[batch.Length];
                    var idx = new int[batch.Length];
                    for (int i = 0; i < idx.Length; i++) idx[i] = i;
                    var view = Il2Native.IL.Reach.RoundFacts.Current;
                    ImportBatch(idx, i =>
                    {
                        var had = Il2Native.IL.Reach.RoundFacts.Current;
                        Il2Native.IL.Reach.RoundFacts.Current = view;
                        try { got[i] = _host.Import(batch[i]); }
                        finally { Il2Native.IL.Reach.RoundFacts.Current = had; }
                    });
                    for (int i = 0; i < batch.Length; i++) _ready[batch[i]] = got[i];
                }
                var m = _work.Dequeue();
                _pending.Remove(m);
                var u = _ready.Remove(m, out var pre) ? pre : _host.Import(m);
                _units[m] = u;
                if (u?.Summary is not { } s) continue;
                Importing = m;
                foreach (var c in s.Calls) Root(c, false);
                foreach (var t in s.Initializes) if (_initialized.Add(t) && !(OnInitialize?.Invoke(t) ?? false) && t.GetStaticConstructor() is { } cctor) Root(cctor);
                foreach (var t in s.Constructs) { _irConstructed.Add(t); Construct(t); }
                foreach (var slot in s.Slots) if (_slotSet.Add(slot)) _slots.Add(slot);
            }
            if (!Dispatch() && !MarksReached() && !BoxesFromIds()) break;
        }
        if (s_trace) Console.Error.WriteLine($"mem: reached {_units.Count} methods ({_units.Count(u => u.Value?.Summary != null)} imported), {_slots.Count} slots, {_constructed.Count} constructed types; {_clock.ElapsedMilliseconds} ms, live heap {(s_heap ? GC.GetTotalMemory(true) / (1 << 20) : -1)} MB, peak {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
    }

    /// <summary>Once a mark can be set (ObjectMarks.SetAt reached), every destroy calls ObjectMarks.OnDestroy and a
    /// finalizable one OnFinalize (Lower/Finalizers.cs: generated code, which no IR edge shows): they are rooted, so
    /// that their facts are solved; out of the solution, every destroy's effects were Wild. True when they were new.
    /// IL2NATIVE_NO_MARKS_ROOTS=1: not rooted.</summary>
    bool MarksReached()
    {
        if (s_noMarksRoots || _marksRooted) return false;
        var setAt = _units.Keys.FirstOrDefault(m => m.GetName() == "SetAt" && m.OwningType is MetadataType mt && mt.GetName() == "ObjectMarks" && mt.GetNamespace() == "Il2Native.Runtime");
        if (setAt == null) return false;
        _marksRooted = true;
        bool any = false;
        foreach (var m in ((MetadataType)setAt.OwningType).GetMethods())
            if (m.GetName() is "OnDestroy" or "OnFinalize" && !_units.ContainsKey(m)) { Root(m); any = true; }
        return any;
    }

    bool _marksRooted;
    static readonly bool s_noMarksRoots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MARKS_ROOTS") == "1";
    static readonly bool s_noStubSummaries = Environment.GetEnvironmentVariable("IL2NATIVE_NO_STUB_SUMMARIES") == "1";

    void Construct(TypeDesc t)
    {
        if (!_constructedSet.Add(t)) return;
        _constructed.Add(t);
        foreach (var m in _host.TypeEdges(t)) Root(m);
        // (a finalizer runs between FinalizerThread.Enter and Leave, and an exception that escapes it goes to Escaped:
        // Lower/Finalizers.cs, generated code, which no IR edge shows)
        if (!_finThreadRooted && Il2Native.IL.Lower.IlCompiler.FinalizerOf(t) != null)
        {
            _finThreadRooted = true;
            if (t.Context.SystemModule.GetType("Il2Native.Runtime"u8, "FinalizerThread"u8, throwIfNotFound: false) is MetadataType ft)
                foreach (var m in ft.GetMethods()) if (m.GetName() is "Enter" or "Leave" or "Escaped") Root(m);
        }
    }
    bool _finThreadRooted;

    /// <summary>Each (constructed type, called slot) pair not yet resolved: its implementation reached. True when
    /// anything new was reached.</summary>
    Il2Native.IL.Lower.DispatchIndex? _index;
    bool Dispatch()
    {
        bool any = false;
        foreach (var slot in _slots.ToList())
        {
            int n = _constructed.Count;
            _index ??= new Il2Native.IL.Lower.DispatchIndex(_host.DispatchDefs);
            foreach (int i in _index.Candidates(_constructed, slot.OwningType, _resolvedUpTo.GetValueOrDefault(slot), n))
                foreach (var impl in CanonDispatch.Impls(_host, _constructed[i], slot))
                {
                    if (!_units.ContainsKey(impl)) { Root(impl); any = true; }
                }
            _resolvedUpTo[slot] = n;
        }
        return any || _work.Count > 0;
    }

    /// <summary>The method as reached here, for lowering (once: its body belongs to the lowering from then on), or null
    /// when it was not reached here.</summary>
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
    HashSet<MethodDesc> CalledInTry(Il2Native.IL.Ir.Body body)
    {
        var r = new HashSet<MethodDesc>();
        foreach (var b in body.Blocks)
        {
            bool inTry = false;
            for (var x = b.Region; x != null && !inTry; x = x.Parent) inTry = x.Kind == Il2Native.IL.Ir.RegionKind.Try;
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
    public HashSet<MethodDesc> LoweredSet() { var r = new HashSet<MethodDesc>(_taken); r.UnionWith(_late); return r; }
    public HashSet<MethodDesc> ReachedSet() { var r = new HashSet<MethodDesc>(); foreach (var m in _order) if (_units[m] is { Summary: not null }) r.Add(m); return r; }

    /// <summary>A method lowering reached and imported itself.</summary>
    public void Late(ImportedMethod u)
    {
        LateImports++; LateMethods.Add(u.Method); _late.Add(u.Method);
        if (s_lateTrace) Console.Error.WriteLine("mem: late import " + u.Method);
        if (s_lateTrace && Environment.GetEnvironmentVariable("IL2NATIVE_LATE_STACK") is { Length: > 0 } ls && u.Method.ToString()!.Contains(ls)) Console.Error.WriteLine(Environment.StackTrace);
        // (the type sets did not see its stores and calls: another round must be made; not for one with no reference
        // in it, operand or value, which can change no type set: Rt.InitFrameObject, which lowering calls for a frame
        // object, imported late in the last round. A method it calls that is new is imported late itself)
        if (_typeSets && !RefFree(u)) _lateRound = true;
        // (a threaded build: the analysis decided its statics' and counts' plainness before this function was known; the next round
        // has it as a seed, with the edges from its requesters, so its statics and the covered functions' on the same statics agree)
        if (Il2Native.IL.Lower.IlCompiler.ThreadBuild && u.Summary is { } lsum && (lsum.StaticsRead.Count > 0 || lsum.StaticsWritten.Count > 0 || lsum.Intrinsics.Count > 0)) _lateRound = true;
        if (ProgramState.IsDependentSetter(u.Method))
        {
            if (_solution?.GroupFacts?.UsedLiteralLeafProof == true)
                throw new InvalidOperationException($"Scan omitted dependent-handle effect {u.Method}; a group proof assumed literal keys have no dependent values.");
            // (from now on the program has dependents; this round's solve left their releases out, so its plans may be
            // wrong: another round must be made, whose solve counts them)
            _state.DependentsSeen = true;
            if (_skipDependents) _lateRound = true;
        }
    }

    bool _skipDependents, _typeSets;

    static bool RefFree(ImportedMethod u) => u.Body is { } b && b.Blocks.All(bl => bl.Phis.Concat(bl.Code).All(n =>
        n.Kind != VK.Ref && !(n.Kind == VK.Ptr && n.Type is ByRefType) && n.A.All(a => a.Kind != VK.Ref && !(a.Kind == VK.Ptr && a.Type is ByRefType))));

    /// <summary>This round's module must not be the one encoded: its solve left out releases a late import showed can
    /// happen (ObjectMarks' [ReleasesDependents]). The round loop goes on (IlCompiler.Compile).</summary>
    public bool NeedsAnotherRound => _lateRound || _roundWhy != null;

    /// <summary>The two reasons for another round, kept apart: a late import the solve did not cover
    /// (Late), and the types lowering constructed (RequestRound, its reason). CheckEncodable raises each one's own error, so
    /// IL2NATIVE_BOXFROMID_CHECK=warn can never turn off the release-effects error.</summary>
    bool _lateRound;
    string? _roundWhy;

    /// <summary>Lowering asks for another round, for the reason given (IlCompiler.BoxFromIdRound).</summary>
    public void RequestRound(string why) => _roundWhy ??= why;

    /// <summary>Before a round's module is encoded: a hard error when it needed another round and none is left.</summary>
    public void CheckEncodable()
    {
        if (_lateRound)
            throw new InvalidOperationException("release effects: a dependent handle's setter was imported late after the last resume, after its solve left dependents' releases out (the engine's resumes ran out)");
        if (_roundWhy != null) BoxFromIdGap(_roundWhy);
    }
    static readonly bool s_verify = Environment.GetEnvironmentVariable("IL2NATIVE_VERIFY") == "1";
    static readonly bool s_lateTrace = Environment.GetEnvironmentVariable("IL2NATIVE_LATE_TRACE") == "1";
    readonly HashSet<MethodDesc> _late = [];

    /// <summary>The methods lowering imported itself, in order: the next round's reach phase starts from them too, so
    /// that the solve covers what the generated code reaches (the generated parts are made during lowering).</summary>
    public readonly List<MethodDesc> LateMethods = [];

    /// <summary>A type the reach phase found constructed in the IR (not only seeded).</summary>
    public bool IsConstructed(TypeDesc t) => _irConstructed.Contains(t);
    readonly HashSet<TypeDesc> _irConstructed = [];

    /// <summary>Lowering took the method from the reach phase, or imported it itself.</summary>
    public bool WasLowered(MethodDesc m) => _taken.Contains(m) || _late.Contains(m);

    /// <summary>A type constructed by something the IR does not show (the generated code, the round before's lowering):
    /// its dispatch and finalizer are reached too.</summary>
    public void SeedConstructed(TypeDesc t) => Construct(t);

    // ------------------------------------------------------------------ phase 2: solve

    /// <summary>The solution over what was reached (section 3). Called once the reach phase is done.</summary>
    public MethodDesc? Entry { get; set; }

    public ProgramSolution Solve(bool scanInputsSupplied = false) => SolveCore(scanInputsSupplied, null);

    internal ProgramSolution Solve(Il2Native.IL.Reach.Dataflow.ScanReachInputs? scanInputs) =>
        SolveCore(scanInputs != null, scanInputs?.GuardSources);

    ProgramSolution SolveCore(bool scanInputsSupplied, FrozenDictionary<MethodDesc, GuardCandidateSource>? guardSources)
    {

        // (ObjectMarks' [ReleasesDependents] contract: dependents exist only once WeakSlots.LinkDependent or
        // ExchangeDependent can run, in any round of this program, a late import included; round 0 cannot know its own
        // late imports yet, so the rule starts at round 1)
        var state = _state;
        if (_order.Any(ProgramState.IsDependentSetter)) state.DependentsSeen = true;
        bool skip = !state.DependentsSeen && state.Solves > 0;
        state.Solves++;
        _skipDependents = skip;
        var sol = new ProgramSolution(_host, state.CloneAudit)
        {
            Entry = Entry, FinalRound = _host.FinalRound, ResourcePolicy = _resources, Sources = _sources,
            DependentsReleased = !skip, DependentHandlesSeen = state.DependentsSeen,
            GuardSources = guardSources ?? _order.Where(m => _units[m]?.GuardSource != null)
                .ToFrozenDictionary(m => m, m => _units[m]!.GuardSource!.Value),
        };
        // (Signatures.Compute reads covered bodies, read-only, before lowering takes them)
        sol.BodyOf = m => _units.TryGetValue(m, out var u) ? u?.ReadBody() : null;
        foreach (var m in _order)
        {
            // (an ILLink substitution's stub: it returns its constant and does nothing else, so it is in the solution with
            // no effects; out of it, every call of it was a call the solve cannot see, Wild. EventSource.IsEnabled is
            // one, on ArrayPool's paths. IL2NATIVE_NO_STUB_SUMMARIES=1: left out)
            if (_units[m] is { Summary: null, Substituted: true, Error: null } su && !s_noStubSummaries) su.Summary = new MethodSummary(m) { MayReturn = true };
            if (_units[m] is { Summary: { } s } u) sol.AddMethod(m, s, null, null,
                u.Body is { } tb ? CalledInTry(tb) : u.Body == null && (u.Il == null || u.Substituted) ? [] : null);
        }
        foreach (var t in _constructed) sol.AddConstructed(t);
        foreach (var slot in _slots) sol.AddSlot(slot);
        sol.EndReach();
        Il2Native.IL.Lower.PhaseLog.Mark("   summaries");
        sol.HeldBodies = m => _units.TryGetValue(m, out var u) && u is { Error: null, Substituted: false } ? u.Body : null;
        // (the address sites' index of calls, Memory/AddressSites.cs: the type sets and the groups ask it)
        sol.PrepareAddressSites();
        // A solve seeded by the scanner's published method and construction facts can
        // use its normal type analysis immediately. A legacy reach-only round does not
        // have those declarations in its initial input.
        if (scanInputsSupplied || state.Solves > 1) { sol.SolveTypeSets(_externalRoots); sol.DumpTypeSets(); Il2Native.IL.Lower.PhaseLog.Mark("   type sets"); if (!Discovery) sol.SolveSiteTokens(_externalRoots); if (sol.SiteTokensSolved) Il2Native.IL.Lower.PhaseLog.Mark("   site tokens"); }
        _typeSets = sol.TypeSetsSolved;
        // (the released types before the groups: the groups' proofs (OwnedStores, through the owners' body flows) ask
        // for the solved facts, whose release effects are made from them once; asked before, every method released
        // anything and the facts stayed Wild for the round. They read only the type sets, solved above)
        foreach (var m in _order)
            if (_units[m] is { Summary: { } } u)
            {
                Func<Il2Native.IL.Ir.Node, IEnumerable<TypeDesc>?>? exact = sol.TypeSetsSolved ? n => sol.ExactTypes(m, n) : null;
                sol.SetReleased(m, u.Body is { } b ? ProgramSolution.ReleasedTypes(b, skip, exact: exact, holds: sol) : u.Body == null && (u.Il == null || u.Substituted) ? [] : null,
                    u.Body is { } rb ? ProgramSolution.ReleasedOnReturn(rb, skip, NeverReturns, exact, sol) : u.Body == null && (u.Il == null || u.Substituted) ? [] : null);
                if (s_verify && u.Body is { } vb && ProgramSolution.ReleaseViolations(vb, skip, exact) is { Count: > 0 } bad)
                    throw new InvalidOperationException("release effects: " + m + ": " + string.Join("; ", bad));
            }
        Il2Native.IL.Lower.PhaseLog.Mark("   released");
        sol.ReleasedSet = true;
        if (!Discovery) sol.SolveGroups();
        Il2Native.IL.Lower.PhaseLog.Mark("   groups");
        // (the freeze, last in the solve: every whole-program answer lowering reads, the ownership facts among them, is
        // computed here; lowering, parallel, only reads)
        if (!Discovery) sol.Freeze();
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
        if (s_trace) Console.Error.WriteLine($"mem: lowering took {_taken.Count} reached methods, imported {LateImports} late; {Unused} reached methods never lowered; {_clock.ElapsedMilliseconds} ms since the reach phase began, live heap {(s_heap ? GC.GetTotalMemory(true) / (1 << 20) : -1)} MB, peak {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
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
    /// <summary>A covered method's body before lowering takes it (Signatures.Compute reads it; null once taken or when there is none).
    /// Use BodyOf when you need a body (it imports again when the held one is gone); HeldBody when you would rather skip the method than pay for an import.</summary>
    public Func<MethodDesc, Il2Native.IL.Ir.Body?> BodyOf { get; internal set; } = _ => null;
    internal Func<MethodDesc, Body?>? HeldBodies;
    /// <summary>The body the reach phase imported for a method, while lowering has not taken it (null otherwise, and
    /// with IL2NATIVE_MEM_REIMPORT=1). Read only: the IR inliner (Ir/Inline.cs) copies it instead of importing the
    /// method again. Use HeldBody when you would rather skip the method than pay for an import; BodyOf when you need a body.</summary>
    public Body? HeldBody(MethodDesc m) => HeldBodies?.Invoke(m);
    readonly IdTable<MethodDesc> _methods = new();
    readonly IdTable<TypeDesc> _types = new();
    /// <summary>The methods of the solution, by MethodId (assigned on first use, in stable order).</summary>
    public IdTable<MethodDesc> Methods { get { EnsureIds(); return _methods; } }
    /// <summary>Type ids: the constructed types first (in stable order), then declared types a Cone names.</summary>
    public IdTable<TypeDesc> Types { get { EnsureIds(); return _types; } }
    public readonly KeyTable Keys = new();
    public readonly SiteTable Sites = new();
    public readonly SetPool Pool = new();
    readonly List<MethodDesc> _arrival = [];
    readonly Dictionary<MethodDesc, MethodSummary> _summaries = new();
    readonly List<TypeDesc> _constructed = [];
    public readonly List<MethodDesc> Slots = [];
    readonly Dictionary<MethodDesc, MethodDesc[]> _targets = new();
    MethodFacts[]? _facts;
    bool _frozen;

    internal ResourceStrings? ResourcePolicy { get; init; }
    internal DefinitionSources? Sources { get; init; }
    internal FrozenDictionary<MethodDesc, GuardCandidateSource> GuardSources { get; init; } =
        FrozenDictionary<MethodDesc, GuardCandidateSource>.Empty;
    internal Body ImportForAnalysis(MethodDesc method, Internal.IL.MethodIL il) =>
        Importer.Import(method, il, Sources?.Read(il) ?? MethodSourceShape.Read(il), null, ResourcePolicy, intrinsics: _intrinsics);
    internal CloneAuditState CloneAudit { get; }
    readonly RuntimeIntrinsicInputs _intrinsics;
    internal ProgramSolution(IReachHost host, CloneAuditState cloneAudit)
    {
        _host = host;
        CloneAudit = cloneAudit;
        _intrinsics = host.IntrinsicInputs;
    }

    /// <summary>The late-imported seeds with their requesters (IReachHost.SeedNeeds).</summary>
    internal Dictionary<MethodDesc, MethodDesc[]?>? SeedNeeds => _host.SeedNeeds;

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

    static readonly bool s_noSiteEffects = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SITE_EFFECTS") == "1";

    /// <summary>Array.Clear(Array), Array.Clear(Array, int, int) and Il2NativeArrays.ClearCounted: on the runs that
    /// return, each writes only the elements of the array it is given, zeros over them, and releases their old values
    /// (Array.Mono.cs, Boundary/Arrays.cs: ClearCounted's ClearElements when the elements hold counts, else the raw
    /// clears). By name, a contract of this repository's files.</summary>
    static bool ClearsElements(MethodDesc c) => c.Signature.Length is 1 or 3 && c.OwningType is MetadataType t && t.Module == t.Context.SystemModule
        && (c.GetName() == "Clear" && t.GetName() == "Array" && t.GetNamespace() == "System" || c.GetName() == "ClearCounted" && t.GetName() == "Il2NativeArrays" && t.GetNamespace() == "Il2Native.Runtime");

    /// <summary>A clear's effects at a call site (ClearsElements), on its returning runs, when the type sets know the
    /// array and no element type it can be holds a count: the elements' keys, nothing released. Null: not such a call,
    /// or not known (the callee's own effects). IL2NATIVE_NO_SITE_EFFECTS=1: never.</summary>
    public KeySet? ElementsClearedAt(MethodDesc caller, Il2Native.IL.Ir.Node call)
    {
        if (s_noSiteEffects || !TypeSetsSolved || call.Op != Il2Native.IL.Ir.Opc.Call || call.X is not MethodDesc c || !ClearsElements(c) || call.A.Length == 0) return null;
        if (ExactTypes(caller, call.A[0]) is not { } ts) return null;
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
        if (s_noSiteEffects || !TypeSetsSolved || !ClearsElements(callee) || HeldBody(caller) is not { } body) return null;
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
    internal static (TypeDesc, int, FieldDesc?, MethodDesc?)[] ReleasedOnReturn(Il2Native.IL.Ir.Body body, bool skipDependents, Func<MethodDesc, bool>? neverReturns = null, Func<Il2Native.IL.Ir.Node, IEnumerable<TypeDesc>?>? exact = null, ProgramSolution? holds = null)
    {
        var all = ReleasedTypes(body, skipDependents, onlyReturning: true, argsApart: true, neverReturns: neverReturns, exact: exact, holds: holds);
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
    static MethodDesc? GetterCall(Il2Native.IL.Ir.Node n)
    {
        if (IsForward(n)) n = n.A[0];
        return n.Op == Il2Native.IL.Ir.Opc.Call && (Il2Native.IL.Ir.CallKind)n.Sub == Il2Native.IL.Ir.CallKind.Direct && n.A.Length == 0 && n.X is MethodDesc m && m.Signature.IsStatic ? m : null;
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
            if (Covers(m) && m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod typical)
            {
                Internal.IL.MethodIL il = Internal.IL.EcmaMethodIL.Create(typical);
                if (m != typical) il = new Internal.IL.InstantiatedMethodIL(m, il);
                var body = ImportForAnalysis(m, il);
                bool any = false, ok = true;
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                    {
                        if (n.Op == Il2Native.IL.Ir.Opc.Ret) { any = true; if (n.A.Length != 1 || StaticReadOnlyLoad(n.A[0]) is not { } f || !Persistent(f)) ok = false; }
                        else if (n.Op is Il2Native.IL.Ir.Opc.Call or Il2Native.IL.Ir.Opc.CallI or Il2Native.IL.Ir.Opc.NewObj or Il2Native.IL.Ir.Opc.StFld or Il2Native.IL.Ir.Opc.StSFld or Il2Native.IL.Ir.Opc.StElem or Il2Native.IL.Ir.Opc.StInd or Il2Native.IL.Ir.Opc.CpBlk or Il2Native.IL.Ir.Opc.VarSt) ok = false;
                    }
                r = any && ok;
            }
        }
        catch (Exception) { r = false; }
        return r;
    }

    /// <summary>The static readonly field a value is read from (LdSFld, or a cast of one), or null.</summary>
    static FieldDesc? StaticReadOnlyLoad(Il2Native.IL.Ir.Node n)
    {
        if (IsForward(n)) n = n.A[0];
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


    /// <summary>IL2NATIVE_NO_STOREIDX=1: every question is answered by the scan of all summaries it replaced (an A/B switch).</summary>
    static readonly bool s_noStoreIdx = Environment.GetEnvironmentVariable("IL2NATIVE_NO_STOREIDX") == "1";

    /// <summary>The methods that store the static (its key or its StaticsWritten), in method order.</summary>
    internal List<MethodDesc> StaticWritersOf(FieldDesc f)
    {
        if (!s_noStoreIdx) return StoreIdx.StaticWriters.GetValueOrDefault(f) ?? [];
        var key = MemKey.Static(f);
        var slow = new List<MethodDesc>();
        foreach (var m in Methods.Items)
            if (_summaries.TryGetValue(m, out var su) && su != null && (su.Stores.Contains(key) || su.StaticsWritten.Any(x => x.GetTypicalFieldDefinition() == f))) slow.Add(m);
        return slow;
    }

    /// <summary>Some method has no summary (it could store anything).</summary>
    internal bool AnyMissingSummary
    {
        get
        {
            if (!s_noStoreIdx) return StoreIdx.AnyMissing;
            foreach (var m in Methods.Items) if (!_summaries.TryGetValue(m, out var su) || su == null) return true;
            return false;
        }
    }

    /// <summary>The methods whose StaticsWritten has the static, in method order.</summary>
    internal List<MethodDesc> StaticsWrittenByOf(FieldDesc f)
    {
        if (!s_noStoreIdx) return StoreIdx.StaticsWrittenBy.GetValueOrDefault(f) ?? [];
        var slow = new List<MethodDesc>();
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su && su.StaticsWritten.Any(x => x.GetTypicalFieldDefinition() == f)) slow.Add(m);
        return slow;
    }

    /// <summary>The methods that store the key and how many times each, in method order.</summary>
    internal List<(MethodDesc M, int N)> StoresOfKey(MemKey key)
    {
        if (!s_noStoreIdx) return StoreIdx.Stores.GetValueOrDefault(key) ?? [];
        var slow = new List<(MethodDesc, int)>();
        foreach (var m in Methods.Items)
        {
            if (Summary(m) is not { } su) continue;
            int n = su.Stores.Count(x => x == key);
            if (n > 0) slow.Add((m, n));
        }
        return slow;
    }

    /// <summary>Some method takes the address of the field.</summary>
    internal bool AddressTaken(MemKey fieldKey)
    {
        if (!s_noStoreIdx) return StoreIdx.AddrFields.Contains(fieldKey);
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
                foreach (var (sf, _, a) in su.FieldStores) if (a && MemKey.Field(sf) == fieldKey) return true;
        return false;
    }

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
        if (!f.IsStatic || !f.IsInitOnly || f.IsThreadStatic || Il2Native.IL.Reach.ProgramFacts.Off) return false;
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
            if (writer.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod typical) return false;
            Internal.IL.MethodIL il = Internal.IL.EcmaMethodIL.Create(typical);
            if (writer != typical) il = new Internal.IL.InstantiatedMethodIL(writer, il);
            var body = ImportForAnalysis(writer, il);
            var looping = new HashSet<Il2Native.IL.Ir.Block>();
            foreach (var b in body.Blocks)
            {
                var seen = new HashSet<Il2Native.IL.Ir.Block>();
                var work = new Stack<Il2Native.IL.Ir.Block>(b.Succs);
                while (work.Count > 0) { var x = work.Pop(); if (x == b) { looping.Add(b); break; } if (seen.Add(x)) foreach (var t in x.Succs) work.Push(t); }
            }
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                {
                    if (n.Op == Il2Native.IL.Ir.Opc.LdSFldA && n.X is FieldDesc af && af.GetTypicalFieldDefinition() == f) return false;
                    if (n.Op == Il2Native.IL.Ir.Opc.StSFld && n.X is FieldDesc sf && sf.GetTypicalFieldDefinition() == f && looping.Contains(b)) return false;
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
        bool r = f.IsStatic && !f.IsThreadStatic && !Il2Native.IL.Reach.ProgramFacts.Off;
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
    static Dictionary<int, List<TypeDesc?>> VarStores(Il2Native.IL.Ir.Body body)
    {
        var taken = new HashSet<int>();
        var r = new Dictionary<int, List<TypeDesc?>>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Il2Native.IL.Ir.Opc.LocA) taken.Add((int)n.I);
                else if (n.Op == Il2Native.IL.Ir.Opc.VarSt && n.A.Length > 0)
                {
                    if (!r.TryGetValue((int)n.I, out var l)) r[(int)n.I] = l = [];
                    var v = n.A[0];
                    if (v.Op != Il2Native.IL.Ir.Opc.LdNull && !l.Contains(v.Type)) l.Add(v.Type);
                }
            }
        foreach (int t in taken) r.Remove(t);
        // (a struct argument's or a parameter's own storage may hold what the caller put there)
        foreach (var k in r.Keys.ToList()) if (body.Vars[k].ArgIndex >= 0) r.Remove(k);
        return r;
    }

    static bool IsForward(Il2Native.IL.Ir.Node n) => n.Op is Il2Native.IL.Ir.Opc.CastClass or Il2Native.IL.Ir.Opc.IsInst
        || n.Op == Il2Native.IL.Ir.Opc.Call && n.A.Length == 1 && n.X is MethodDesc m && m.GetName() == "As" && m.OwningType is MetadataType t && t.GetName() == "Unsafe";

    internal static TypeDesc[] ReleasedTypes(Il2Native.IL.Ir.Body body, bool skipDependents = false, bool onlyReturning = false, bool argsApart = false, Func<MethodDesc, bool>? neverReturns = null, Func<Il2Native.IL.Ir.Node, IEnumerable<TypeDesc>?>? exact = null, ProgramSolution? holds = null)
    {
        // (holds: the solution whose type sets say what a field or an element can hold, for the old value a store of a
        // reference into one releases; IL2NATIVE_NO_DESTROY_FIELD_SETS=1, or not solved: the declared type's cone)
        if (s_noDestroyFieldSets || holds is { TypeSetsSolved: false }) holds = null;
        // (onlyReturning: the blocks from which a return is reachable, through branches and handlers; a block that can
        // only end in a throw releases on the way out by its exception)
        HashSet<Il2Native.IL.Ir.Block>? returning = null;
        if (onlyReturning)
        {
            var preds = new Dictionary<Il2Native.IL.Ir.Block, List<Il2Native.IL.Ir.Block>>();
            foreach (var b in body.Blocks)
                // (a block that calls a method that never returns goes on only by that call's exception)
                foreach (var t in (neverReturns != null && b.Code.Any(n => n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc cm && neverReturns(cm)) ? [] : b.Succs).Concat(Il2Native.IL.Ir.Ownership.ExceptionSuccs(b)))
                {
                    if (!preds.TryGetValue(t, out var l)) preds[t] = l = [];
                    l.Add(b);
                }
            returning = [];
            var work = new Stack<Il2Native.IL.Ir.Block>(body.Blocks.Where(b => b.Term?.Op == Il2Native.IL.Ir.Opc.Ret));
            while (work.Count > 0)
            {
                var b = work.Pop();
                if (!returning.Add(b)) continue;
                foreach (var p in preds.GetValueOrDefault(b) ?? []) work.Push(p);
            }
            // (a finally or fault block runs on the way to a return too: its end continues to the leave targets)
            foreach (var r in body.Regions)
                if (r.Kind is Il2Native.IL.Ir.RegionKind.Finally or Il2Native.IL.Ir.RegionKind.Fault)
                    foreach (var fb in Il2Native.IL.Ir.Ownership.BlocksWithin(r)) returning.Add(fb);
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
            if (returning != null && !returning.Contains(b)) continue;
            foreach (var n in b.Phis.Concat(b.Code))
            {
                // (null, literal strings and type objects hold no count: immortal, FunctionLowering's TypeOf)
                if (n.Op is Il2Native.IL.Ir.Opc.LdNull or Il2Native.IL.Ir.Opc.LdStr or Il2Native.IL.Ir.Opc.TypeOf) continue;
                if (dependents && IsBorrow(n)) continue;
                // (a parameter's object, or a cast of it, is not the method's to free: the caller holds it for the whole
                // call, or hands its count over at its last use, and then counts that release as its own at the call,
                // Borrows' moved operands. So a method's releases never include its parameters)
                if (n.Kind == Il2Native.IL.Ir.VK.Ref && (n.Op == Il2Native.IL.Ir.Opc.Arg || IsForward(n) && n.A[0].Op == Il2Native.IL.Ir.Opc.Arg)) continue;
                // (argsApart: the values read from statics and getters are listed apart, ReleasedOnReturn)
                if (argsApart && n.Kind == Il2Native.IL.Ir.VK.Ref && (StaticReadOnlyLoad(n) != null || GetterCall(n) != null)) continue;
                // (Generics.New<T..>("Name"): an object of exactly the type its literal names, MethodSummary.NewByName)
                if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc nm && MethodSummary.NewByName(nm, n) is { } made) { set.Add(made.OwningType); continue; }
                // (one lowering makes a trap: no value, nothing to release)
                if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc tm && MethodSummary.NewTraps(tm, n)) continue;
                // (a reference whose exact types the type sets know: those, not its static type's cone)
                if (n.Kind == Il2Native.IL.Ir.VK.Ref && exact?.Invoke(n) is { } ets) foreach (var et in ets) set.Add(et);
                else Add(n.Type, n.Kind);
                switch (n.Op)
                {
                    case Il2Native.IL.Ir.Opc.StFld or Il2Native.IL.Ir.Opc.StSFld when n.X is FieldDesc f:
                        if (holds != null && !f.FieldType.IsValueType && Il2Native.IL.Ir.Kinds.Of(f.FieldType) == Il2Native.IL.Ir.VK.Ref && holds.FieldHolds(f) is { } fh) foreach (var h in fh) set.Add(h);
                        else Slot(f.FieldType);
                        break;
                    case Il2Native.IL.Ir.Opc.StElem:
                    {
                        var et = n.A[0].Type is ArrayType at ? at.ElementType : n.A[2].Type;
                        if (holds != null && et is { IsValueType: false } && Il2Native.IL.Ir.Kinds.Of(et) == Il2Native.IL.Ir.VK.Ref && n.A[0].Type is ArrayType && holds.ElementsHold(et) is { } eh) foreach (var h in eh) set.Add(h);
                        else Slot(et);
                        break;
                    }
                    case Il2Native.IL.Ir.Opc.VarSt:
                    {
                        // (a frame variable whose address is never taken holds only what this body stores into it:
                        // its old value is one of those, a pinned local's hidden root among them)
                        int slot = (int)n.I;
                        var vt = body.Vars[slot].Type;
                        if (body.Vars[slot].Kind == Il2Native.IL.Ir.VK.Ref && (varStores ??= VarStores(body)).TryGetValue(slot, out var stored))
                            foreach (var t in stored) Add(t, Il2Native.IL.Ir.VK.Ref);
                        else Slot(vt);
                        break;
                    }
                    // (lowering releases a slot's old value only for a counted value stored: a reference, a struct with
                    // references; InitObj clears the struct type it names)
                    case Il2Native.IL.Ir.Opc.StInd when n.A.ElementAtOrDefault(1) is { } sv:
                    {
                        // (the old value is of the slot's type: the address's, else the instruction's, else anything)
                        var slotType = n.A[0].Type is ByRefType br ? br.ParameterType : n.X as TypeDesc;
                        if (sv.Kind == Il2Native.IL.Ir.VK.Ref) Add(slotType is { IsValueType: false } ? slotType : obj, Il2Native.IL.Ir.VK.Ref);
                        else if (sv.Kind == Il2Native.IL.Ir.VK.Struct) Slot(slotType ?? sv.Type);
                    }
                        break;
                    case Il2Native.IL.Ir.Opc.InitObj: Slot(n.X as TypeDesc); break;
                    // (CpBlk and InitBlk lower to memory.copy and memory.fill: no count, nothing released)
                    // (Rt.ReleaseElements<T>(addr, count): T's at an address, the elements' type itself)
                    case Il2Native.IL.Ir.Opc.Call when n.X is MethodDesc rm && rm.GetName() == "ReleaseElements" && IsRt(rm) && rm.HasInstantiation: Slot(rm.Instantiation[0]); break;
                    // (the runtime's own code releasing a parameter by hand, Rt.Release(p): that one is the method's)
                    case Il2Native.IL.Ir.Opc.Call when n.X is MethodDesc pm && pm.GetName() == "Release" && IsRt(pm) && n.A.Length == 1 && n.A[0] is var pa && (pa.Op == Il2Native.IL.Ir.Opc.Arg || IsForward(pa) && pa.A[0].Op == Il2Native.IL.Ir.Opc.Arg):
                        Add(pa.Type, Il2Native.IL.Ir.VK.Ref); break;
                }
            }
        }
        return set.OrderBy(t => StableKey.Of(t), StringComparer.Ordinal).ToArray();
    }

    /// <summary>The dependents' releases count (a dependent can exist: WeakSlots.LinkDependent or ExchangeDependent
    /// reached in some round, or this is round 0); false: ObjectMarks' [ReleasesDependents] methods release none.</summary>
    public bool DependentsReleased { get; internal set; } = true;
    internal bool DependentHandlesSeen { get; init; }

    /// <summary>This round's module is the one encoded (IReachHost.FinalRound). The solve's passes that only shape the encoded module run in it alone: OwnedStores'
    /// cases that read the ownership facts, as Moves' takes do in the plan.</summary>
    public bool FinalRound { get; init; } = true;

    /// <summary>The released types of every method are set (Solver.Solve sets them before the groups); the facts,
    /// whose release effects are made from them once, cannot be solved before.</summary>
    internal bool ReleasedSet { get; set; }

    static bool ReleasesDependents(MethodDesc m) => m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod em && em.HasCustomAttribute("Il2Native.Runtime", "ReleasesDependentsAttribute");

    /// <summary>Rt.Borrow&lt;T&gt;(int): an object from an address (no count of its own).</summary>
    static bool IsBorrow(Il2Native.IL.Ir.Node n) => n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc m && m.GetName() == "Borrow" && IsRt(m);
    static bool IsRt(MethodDesc m) => m.OwningType is MetadataType t && t.GetName() == "Rt" && t.GetNamespace() == "Il2Native.Runtime";

    /// <summary>The check behind the Rt.Release and Rt.ReleaseElements intrinsics' effects (IntrinsicSignatures: none
    /// of their own, because the solve's release nodes cover them): each such call's operand, followed back through
    /// casts, is a counted value of the body whose static type is in its released types, and not an object made from an
    /// address with a type narrower than object (Rt.Borrow&lt;T&gt;, Unsafe.As of an int), which would claim less than
    /// the object may be. Dependents' releases left out by the [ReleasesDependents] rule are exempt. The problems, or
    /// none. Run in every solve with IL2NATIVE_VERIFY=1.</summary>
    public static List<string> ReleaseViolations(Il2Native.IL.Ir.Body body, bool skipDependents, Func<Il2Native.IL.Ir.Node, IEnumerable<TypeDesc>?>? exact = null)
    {
        var bad = new List<string>();
        var types = ReleasedTypes(body, skipDependents, exact: exact).ToHashSet();
        bool dependents = skipDependents && ReleasesDependents(body.Method);
        var obj = body.Method.Context.GetWellKnownType(WellKnownType.Object);
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op != Il2Native.IL.Ir.Opc.Call || n.X is not MethodDesc rm || !IsRt(rm) || rm.GetName() is not ("Release" or "ReleaseElements") || n.A.Length == 0) continue;
                if (rm.GetName() == "ReleaseElements")
                {
                    // (the elements' type is a type argument: counted or not, it is among the released types when counted)
                    var et = rm.HasInstantiation ? rm.Instantiation[0] : null;
                    if (et == null || et.IsGenericParameter) bad.Add("ReleaseElements without a type");
                    else if (Il2Native.IL.Ir.Kinds.Of(et) is Il2Native.IL.Ir.VK.Ref or Il2Native.IL.Ir.VK.Struct && Il2Native.IL.Ir.Kinds.Counted(et) && !types.Contains(et)) bad.Add($"ReleaseElements<{et}> not among the released types");
                    continue;
                }
                var x = n.A[0];
                for (int guard = 0; guard < 16; guard++)
                {
                    if (dependents && IsBorrow(x)) break;
                    if (x.Kind != Il2Native.IL.Ir.VK.Ref) { bad.Add($"{rm.GetName()} of v{x.Id}, not a reference"); break; }
                    var st = x.Type == null ? obj : !x.Type.IsValueType ? x.Type : x.Type.IsNullable ? x.Type.Instantiation[0] : x.Type;
                    if (exact?.Invoke(x) is { } xs ? !xs.All(types.Contains) : !types.Contains(st)) { bad.Add($"{rm.GetName()} of v{x.Id} ({st}) not among the released types"); break; }
                    if (IsBorrow(x) && x.X is MethodDesc bm && bm.HasInstantiation && !bm.Instantiation[0].IsObject) { bad.Add($"{rm.GetName()} of Rt.Borrow<{bm.Instantiation[0]}>: narrower than the object may be"); break; }
                    if (x.Op is Il2Native.IL.Ir.Opc.CastClass or Il2Native.IL.Ir.Opc.IsInst || x.Op == Il2Native.IL.Ir.Opc.Call && x.A.Length == 1 && x.X is MethodDesc am && am.GetName() == "As" && am.OwningType is MetadataType ut && ut.GetName() == "Unsafe") { x = x.A[0]; continue; }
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
    /// and cost nothing. IL2NATIVE_NO_OWNERS=1: not solved.</summary>
    internal void Freeze()
    {
        _ = Threaded;
        _ = ReflectionSetsFields;
        _ = StoreIdx;
        if (ImmortalRootsOn) _ = ImmortalTypes;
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
        // t282). IL2NATIVE_NO_ESCAPE_AT_FREEZE=1: on first use)
        if (Threaded && !s_noEscapeAtFreeze) _ = ThreadEscape;
    }
    static readonly bool s_noEscapeAtFreeze = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ESCAPE_AT_FREEZE") == "1";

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
    public bool Threaded => _threaded ??= !_intrinsics.NoThreads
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
        if (_targets.TryGetValue(slot, out var r)) return r;
        var set = new HashSet<MethodDesc>();
        // (only the constructed types the slot's owner admits can implement it: its cone)
        foreach (int i in ConeOf(slot.OwningType)) set.UnionWith(CanonDispatch.Impls(_host, _all![i], slot));
        r = set.OrderBy(m => StableKey.Of(m), StringComparer.Ordinal).ToArray();
        _targets[slot] = r;
        return r;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(MethodDesc, TypeDesc), MethodDesc[]> _targetsByReceiver = new();

    /// <summary>A virtual or interface call's targets: the slot's implementations over the constructed types its
    /// receiver's static type admits (all the slot's targets when the receiver's type says nothing more).</summary>
    public IReadOnlyList<MethodDesc> Targets(MethodDesc slot, TypeDesc? receiver)
    {
        if (receiver == null || receiver.IsObject || receiver == slot.OwningType || receiver.IsGenericParameter || receiver.IsValueType || receiver.IsPointer || receiver.IsByRef || receiver.IsCanonicalSubtype(CanonicalFormKind.Any)) return Targets(slot);
        if (_targetsByReceiver.TryGetValue((slot, receiver), out var r)) return r;
        var set = new HashSet<MethodDesc>();
        foreach (int i in ConeOf(receiver)) set.UnionWith(CanonDispatch.Impls(_host, _all![i], slot));
        r = set.OrderBy(m => StableKey.Of(m), StringComparer.Ordinal).ToArray();
        return _targetsByReceiver.GetOrAdd((slot, receiver), r);
    }

    /// <summary>A call's possible targets: the method itself for a direct call, else the slot's targets over the call's
    /// receiver types.</summary>
    public IReadOnlyList<MethodDesc> CallTargets(Node call)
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
    public IReadOnlyList<(TypeDesc Type, MethodDesc Impl)>? GuardTargets(MethodDesc caller, Node call, int max)
    {
        if (call.Op != Il2Native.IL.Ir.Opc.Call || call.X is not MethodDesc m || (CallKind)call.Sub == CallKind.Direct || call.A.Length == 0) return null;
        List<TypeDesc> types;
        if (ExactTypes(caller, call.A[0]) is { } exact) types = exact.ToList();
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
    public TypeSet ReceiverTypes(Node call)
    {
        if (call.X is not MethodDesc m || call.A.Length == 0) return TypeSet.Empty;
        var recv = call.A[0];
        if (recv.Op == Opc.NewObj && recv.X is MethodDesc ctor && Types.IdOf(ctor.OwningType) is int id and >= 0) return new TypeSet(Pool.Of(id), -1);
        var declared = recv.Type is { IsValueType: false } rtype ? rtype : m.OwningType;
        // (a canonical form admits every type, as object does: ConeOf)
        if (declared.IsCanonicalSubtype(CanonicalFormKind.Any)) declared = declared.Context.GetWellKnownType(WellKnownType.Object);
        int cone = Types.Intern(declared);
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

    /// <summary>Effects of an intrinsic call (its body is the compiler's own): the table of Memory/IntrinsicSignatures.cs
    /// once it exists; until then, any key.</summary>
    public static Func<ProgramSolution, MethodDesc, MethodDesc, KeySet> IntrinsicEffects = (_, _, _) => KeySet.All;
    /// <summary>The effects a method declares ([Il2Native.Runtime.DeclaredEffects]: the heap's entry points), from
    /// Memory/IntrinsicSignatures.cs; null: solve its body.</summary>
    public static Func<ProgramSolution, MethodDesc, KeySet?> DeclaredEffects = (_, _) => null;

    /// <summary>Mods, release effects, throw/return and lifetime observation over the call graph: Tarjan's strongly
    /// connected components, callees first, each component joined to its fixed point.</summary>
    void SolveFacts()
    {
        if (_facts != null) return;
        if (!_frozen) throw new InvalidOperationException("the solution is asked for facts before the reach phase ended");
        if (!ReleasedSet) throw new InvalidOperationException("the solution is asked for facts before its released types are set");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int n = Methods.Count;
        // (3.6: a release runs the destroys of the value's types, the finalizers below them and the marks' hooks. Each
        // distinct set of such targets is one node of the graph (a release node, ids from n), so a method's releases
        // are a few edges to release nodes and each set's effects are joined once)
        var setIds = new Dictionary<string, int>();
        var sets = new List<int[]>();
        var setOfType = new Dictionary<TypeDesc, int>();
        int SetOf(TypeDesc t)
        {
            if (setOfType.TryGetValue(t, out int id)) return id;
            var targets = DestroyTargets(t);
            if (targets.Length == 0) id = -1;
            else
            {
                var key = string.Join(",", targets);
                if (!setIds.TryGetValue(key, out id)) { id = sets.Count; setIds[key] = id; sets.Add(targets); }
            }
            setOfType[t] = id;
            return id;
        }
        var relOf = new int[n][];
        for (int i = 0; i < n; i++)
        {
            var types = _released.GetValueOrDefault(Methods[i]) ?? [Object];
            var l = new SortedSet<int>();
            foreach (var t in types) if (SetOf(t) is int sid and >= 0) l.Add(n + sid);
            relOf[i] = [.. l];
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
        // (the components over calls and releases together: a finalizer's releases can reach back)
        var edges = new List<int>[total];
        for (int i = 0; i < total; i++) { edges[i] = [.. succ[i]]; edges[i].AddRange(rel[i]); }
        long tGraph = clock.ElapsedMilliseconds;
        foreach (var comp in Components(edges))
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (int i in comp)
                {
                    var f = facts[i];
                    foreach (int j in succ[i])
                    {
                        var g = facts[j];
                        var mods = Join(Join(f.Mods, g.Mods), g.ReleaseEffects);
                        bool thr = f.MayThrow | g.MayThrow, obs = f.ObservesLifetime | g.ObservesLifetime;
                        if (mods != f.Mods || thr != f.MayThrow || obs != f.ObservesLifetime) { f.Mods = mods; f.MayThrow = thr; f.ObservesLifetime = obs; changed = true; }
                    }
                    if (f.ReleaseEffects.Wild) continue;
                    foreach (int j in rel[i])
                    {
                        var g = facts[j];
                        var re = Join(Join(f.ReleaseEffects, g.Mods), g.ReleaseEffects);
                        if (re != f.ReleaseEffects) { f.ReleaseEffects = re; changed = true; }
                        if (re.Wild) break;
                    }
                }
            }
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
        var rgraph = new List<int>[n];
        for (int i = 0; i < n; i++) rgraph[i] = rsucc[i].Select(e => e.Callee).Distinct().ToList();
        foreach (var comp in Components(rgraph))
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (int i in comp)
                {
                    if (rmods[i].Wild) continue;
                    foreach (var (j, full) in rsucc[i])
                    {
                        // (a callee called inside a try: its whole Mods and release effects; else what it does on
                        // its returning runs, its own releases there included)
                        var x = full ? Join(Join(rmods[i], facts[j].Mods), facts[j].ReleaseEffects) : Join(rmods[i], rmods[j]);
                        if (x != rmods[i]) { rmods[i] = x; changed = true; }
                        if (x.Wild) break;
                    }
                }
            }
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
            r = _coneIndex!.Candidates(_allList!, t, 0, _allList!.Count).Where(i => _all![i].CanCastTo(t)).ToArray();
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

    static readonly bool s_noDestroyFieldSets = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DESTROY_FIELD_SETS") == "1";
    static readonly bool s_noHeldCastFilter = Environment.GetEnvironmentVariable("IL2NATIVE_NO_HELD_CAST_FILTER") == "1";

    /// <summary>What a constructed type's destroy can release: its counted children (ChildTypes), with a reference field
    /// of a class, or an array's reference elements, narrowed to the types the type sets say a load of it gives
    /// (FieldHolds, ElementsHold: what was stored into it, or into the slots it may alias), when they are solved and know it. A destroy releases what a load would see:
    /// Exception._data, an IDictionary, is null or a ListDictionaryInternal, not every finalizable type there is.
    /// IL2NATIVE_NO_DESTROY_FIELD_SETS=1: the declared types.</summary>
    IEnumerable<TypeDesc> HeldTypes(TypeDesc x)
    {
        if (s_noDestroyFieldSets || !TypeSetsSolved) { foreach (var c in ChildTypes(x)) yield return c; yield break; }
        if (x is ArrayType at)
        {
            if (!Il2Native.IL.Ir.Kinds.Counted(at.ElementType)) yield break;
            // (an array's elements are of its element type: a store through a covariant view, an object[] that is a
            // string[], is checked against the array's own element type, so the element key's other types, which a store
            // into an aliasing key adds, are never in this array: ElementsHoldExact. A field holds values of its type, as
            // a load of it reads them, ReadKey. IL2NATIVE_NO_HELD_CAST_FILTER=1: all of the keys' types)
            if (!at.ElementType.IsValueType && (s_noHeldCastFilter ? ElementsHold(at.ElementType) : ElementsHoldExact(at.ElementType)) is { } eh) { foreach (var h in eh) yield return h; }
            else yield return at.ElementType;
            yield break;
        }
        for (var t = x as DefType; t != null; t = t.BaseType)
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic || f.FieldType.IsPointer || f.FieldType.IsByRef || f.FieldType.IsFunctionPointer || f.FieldType.IsGenericParameter || !Il2Native.IL.Ir.Kinds.Counted(f.FieldType)) continue;
                if (!f.FieldType.IsValueType && FieldHolds(f) is { } held) { foreach (var h in held) if (s_noHeldCastFilter || h.CanCastTo(f.FieldType)) yield return h; }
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
        // throw a fresh exception, runs no program code and releases nothing. IL2NATIVE_NO_DECLARED_IMPORTS=1: outside the
        // solution as any other.)
        if (DeclaredImport(this, c) is { } declared) { foreach (int k in declared.Keys.Items) keys.Add(k); f.MayThrow = true; return; }
        // (a callee outside the solution: an import, a P/Invoke, a late import, a runtime helper)
        wild = true; f.MayThrow = true; f.ObservesLifetime = true;
    }

    /// <summary>IL2NATIVE_NO_DECLARED_IMPORTS=1: a host import's [DeclaredEffects] is not read (outside the solution: Wild).</summary>
    static readonly bool s_noDeclaredImports = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DECLARED_IMPORTS") == "1";

    /// <summary>A callee outside the solution that is a host import ([Il2Native.Runtime.Import], no body) marked
    /// [DeclaredEffects]: its declared effects (not Wild); else null.</summary>
    internal static KeySet? DeclaredImport(ProgramSolution solution, MethodDesc c)
    {
        if (s_noDeclaredImports || c.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em
            || !em.HasCustomAttribute("Il2Native.Runtime", "ImportAttribute")) return null;
        return DeclaredEffects(solution, c) is { Wild: false } d ? d : null;
    }

    /// <summary>Tarjan's strongly connected components, each component after every component it reaches (callees
    /// first); iterative, in id order.</summary>
    static List<int[]> Components(List<int>[] succ)
    {
        int n = succ.Length, index = 0;
        var idx = new int[n]; var low = new int[n]; var on = new bool[n];
        Array.Fill(idx, -1);
        var stack = new Stack<int>();
        var result = new List<int[]>();
        var call = new Stack<(int v, int i)>();
        for (int root = 0; root < n; root++)
        {
            if (idx[root] >= 0) continue;
            call.Push((root, 0));
            while (call.Count > 0)
            {
                var (v, i) = call.Pop();
                if (i == 0) { idx[v] = low[v] = index++; stack.Push(v); on[v] = true; }
                if (i > 0) { int w0 = succ[v][i - 1]; if (on[w0]) low[v] = Math.Min(low[v], low[w0]); }
                bool pushed = false;
                for (; i < succ[v].Count; i++)
                {
                    int w = succ[v][i];
                    if (idx[w] < 0) { call.Push((v, i + 1)); call.Push((w, 0)); pushed = true; break; }
                    if (on[w]) low[v] = Math.Min(low[v], idx[w]);
                }
                if (pushed) continue;
                if (low[v] == idx[v])
                {
                    var comp = new List<int>();
                    int w;
                    do { w = stack.Pop(); on[w] = false; comp.Add(w); } while (w != v);
                    comp.Sort();
                    result.Add(comp.ToArray());
                }
            }
        }
        return result;
    }
}

/// <summary>Private progress of one compilation attempt's legacy rounds. Sharing
/// type metadata with a different attempt cannot share these decisions.</summary>
sealed class ProgramState
{
    public int Solves;
    public bool DependentsSeen;
    internal CloneAuditState CloneAudit { get; } = new();

    /// <summary>WeakSlots.LinkDependent or ExchangeDependent: the only ways a dependent comes to exist.</summary>
    public static bool IsDependentSetter(MethodDesc m) => m.GetName() is "LinkDependent" or "ExchangeDependent"
        && m.OwningType is MetadataType t && t.GetName() == "WeakSlots" && t.GetNamespace() == "Il2Native.Runtime";
}

/// <summary>Call-site exclusions observed by this attempt's clone audits. An
/// exclusion loses a proof, never gains one. Do not use another attempt's
/// decisions even when its type-system metadata is identical.</summary>
internal sealed class CloneAuditState
{
    HashSet<(MethodDesc Caller, MethodDesc Callee, int Position)>? _rejected;

    internal bool Rejected((MethodDesc Caller, MethodDesc Callee, int Position) site) =>
        _rejected?.Contains(site) == true;

    internal void Reject((MethodDesc Caller, MethodDesc Callee, int Position) site) =>
        (_rejected ??= []).Add(site);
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
