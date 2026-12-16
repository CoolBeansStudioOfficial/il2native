#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Internal.TypeSystem;
using PL = Il2Native.IL.Lower.PhaseLog;

// The dependency source over the kept raw bodies and their evaluations (Skeleton.cs): the program
// reached from its roots by the engine, with the facts as cells in the same fixed point.
// - MethodNode: one evaluation of the method's kept raw body (imported once, ME-B.1): its constant propagation reads the facts through
//   RoundFacts, which reads the engine's cells through the node's view: each read recorded, so that the method is evaluated again when
//   what it read descends. Its dependencies are the skeleton's calls whose blocks are executable under what it read (with the site rules:
//   what the import directed by those facts would make), the slots it calls, the types it makes and the static constructors it may start;
//   its contributions are each call's arguments, each field store, each static written, its return, the
//   types Unsafe.As reinterprets, and Bottom for the arguments of what it reaches other than by a call it saw.
// - ConstructedNode: the type is added to the constructed set ('x' all) and to the set under each of its bases and
//   interfaces ('c'); its finalizer.
// - SlotUseNode: the slot's implementations over the constructed types (dynamic: read from the constructed set, and found
//   again as it grows); each is added to the slot's set ('i'), and its arguments are unknown (a dispatch).
// - InitNode: the static constructor, unless the compiler runs it at compile time (Lower/Preinit): then the objects it
//   leaves are constructed and their stores are field contributions; it is reached after all when a reference static it
//   sets is written by reached code (a read of 'w').
// - RootNode: the entry, the exports, the plugins' and the state exports, string (the runtime's own allocation).
// - GvmUseNode: an instantiated generic virtual slot's use, resolved as a SlotUseNode over the instantiated slot (piece
//   reflect's source may add more, into the same 'i' cell).
// Every source that handles a node runs for it (Engine); the other pieces add to a method's processing through
// IImportFacet (Facets, after each evaluation). A helper a fact-guarded rule (the idioms, the format lowering) puts in place of a call
// is declared through IDepSink.Replacement (Evaluation.Introduced). Lowering is still fed by the rounds (piece needs makes the switch).
// il2native's code.
namespace Il2Native.IL.Reach.Dataflow;

/// <summary>What the method source needs of the compiler beyond IReachHost (Lower/IlCompiler's part in this file).</summary>
public interface IDataflowHost : IReachHost
{
    ProgramFacts ProgramFacts { get; }
    TypeSystemContext TypeSystem { get; }
    /// <summary>The compile-time run of a type's static constructor: the statics it leaves (null: it cannot run at compile time).</summary>
    PreinitStatics? Preinit(MetadataType t);
    /// <summary>The methods code outside the program calls: the entry, the exports, the plugins' and the state exports.</summary>
    IEnumerable<MethodDesc> Roots(MethodDesc? entry);
    /// <summary>The method's kept raw body (ME-B.1: imported once per compile with no facts, KeptBodies); null: lowering makes its
    /// function without IL (an array's method, a delegate's Invoke, an import, a P/Invoke), nothing to import.</summary>
    KeptBody? Kept(MethodDesc m);
    /// <summary>The compile's kept raw bodies (shared by the engine's host and the compiler that solves and lowers).</summary>
    KeptBodies KeptBodies { get; }
}

/// <summary>A static constructor run at compile time: each static's value as a fact (null: not one), whether a reference
/// static is set (a later store makes the constructor run after all), and the objects it leaves with their field stores.
/// Refused: the compile refused it since (Lower/Preinit Refuse, by lowering between the engine's runs), so the constructor
/// runs at run time after all; the objects and stores stay declared, so a resumed run keeps what it had.</summary>
public sealed record PreinitStatics(
    IReadOnlyList<(FieldDesc Field, bool Counted)> Statics,
    IReadOnlyList<TypeDesc> Objects,
    IReadOnlyList<(FieldDesc Field, Val Value)> Stores,
    bool Refused = false);

public sealed class MethodSource : IDependencySource, ISummarySource
{
    /// <summary>Closed path: the dispatches a final body makes on a receiver its constant propagation has Top (no slot use declared for them,
    /// Evaluation.Dispatches), each a TopReceiverSlot; the site's own cell, Cell('x', the site), is the meet of its receiver's values over the imports.</summary>
    public static readonly Cell TopReceiverSlots = new('x', "top receiver slots");
    /// <summary>A method's own Top-receiver sites so far: a set cell its evaluations add to (a method's sites once listed stay listed by its
    /// later evaluations, in the order found: what a node declares only grows, the check's rule).</summary>
    static Cell TopReceiverSitesOf(MethodDesc m) => new('x', new TopReceiverSites(m));
    sealed record TopReceiverSites(MethodDesc Method);
    /// <summary>A read of a node's own output: final whatever the answer, so it is not registered and wakes no one.</summary>
    static readonly AskHint s_ownOutput = new(null, static _ => true);

    /// <summary>The node a slot's use is: an instantiated generic virtual slot's GvmUseNode, else its SlotUseNode.</summary>
    public static DepNode SlotUse(MethodDesc slot) => slot.HasInstantiation && !slot.IsGenericMethodDefinition ? new GvmUseNode(slot.GetMethodDefinition(), slot.Instantiation) : new SlotUseNode(slot);

    internal static readonly Cell AllConstructed = new('x', "all");
    readonly IDataflowHost _host;
    /// <summary>The compiler the source runs for (its kept raw bodies: the counts' report, Engine.cs).</summary>
    internal IDataflowHost Host => _host;
    readonly RoundFacts _view;
    readonly ConcurrentDictionary<MethodDesc, MethodSummary> _summaries = new();
    readonly IReadOnlyList<MethodDesc> _roots;
    /// <summary>The evaluations made (one constant propagation over a kept raw body each, Skeleton.cs).</summary>
    public int Evaluations;
    /// <summary>ME-P (IL2NATIVE_EVALUATIONS): the evaluations made of each method.</summary>
    internal readonly ConcurrentDictionary<MethodDesc, int> EvaluationsOf = new();
    internal static readonly ConcurrentDictionary<MethodDesc, long> M4Ticks = new();
    internal static readonly ConcurrentDictionary<MethodDesc, string> M4Reason = new();
    static void M4R(MethodDesc m, string r) { if (Il2Native.IL.Lower.IlCompiler.M4Dir != null) M4Reason.AddOrUpdate(m, r, (_, o) => o == "eval" ? o : r); }
    static readonly bool s_countEvaluations = Environment.GetEnvironmentVariable("IL2NATIVE_EVALUATIONS") is { Length: > 0 } || Environment.GetEnvironmentVariable("IL2NATIVE_M4") is { Length: > 0 };
    /// <summary>The other pieces' additions to a method's processing, in a fixed order (needs, reflect, generics), called after
    /// each evaluation on its thread.</summary>
    public readonly List<IImportFacet> Facets = [];

    public MethodSource(IDataflowHost host, IReadOnlyList<MethodDesc> roots)
    {
        DispatchFacts.Wired = true;   // (values' receiver cells are contributed: DispatchFacts.Contribute, UnknownReceiver)
        _host = host;
        _roots = roots;
        var p = host.ProgramFacts;
        // (the engine's view of the facts: every read a cell of the engine, through the node being processed)
        _view = new RoundFacts { Optimistic = true, PreinitValue = p.PreinitStatic };
        p.Previous = _view;
        // (the idioms run in the engine: their fact-guarded rules are monotone and declare their helpers as replacements)
        p.NoIdioms = false;
    }

    public bool Handles(DepNode n) => n is MethodNode or ConstructedNode or SlotUseNode or SlotSetNode or GvmUseNode or InitNode or RootNode;

    public MethodSummary? Summary(MethodDesc m) => _summaries.TryGetValue(m, out var s) ? s : null;

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        var before = RoundFacts.Current;
        RoundFacts.Current = facts;
        try
        {
            switch (n)
            {
                case MethodNode { Method: var m }: Method(m, facts, sink); break;
                case ConstructedNode { Type: var t }: Constructed(t, sink); break;
                case SlotUseNode { Slot: var slot }: Slot(n, slot, facts, sink); break;
                case SlotSetNode { Slot: var slot }: Slot(n, slot, facts, sink, use: false); break;
                case GvmUseNode { Slot: var def, Inst: var inst }: Slot(n, _host.TypeSystem.GetInstantiatedMethod(def, inst), facts, sink); break;
                case InitNode { Type: var t }: Init(t, sink); break;
                case RootNode:
                    foreach (var m in _roots) { sink.Static(new MethodNode(m), "root"); Unknown(m, sink); }
                    sink.Static(new ConstructedNode(StringType), "the runtime's strings");
                    break;
            }
        }
        finally { RoundFacts.Current = before; }
    }

    TypeDesc StringType => _host.TypeSystem.GetWellKnownType(WellKnownType.String);

    /// <summary>A method reached other than by a call the import saw (a root, a dispatch, a function pointer, a finalizer):
    /// its arguments are not known, and its 'u' cell is Bottom.</summary>
    static void Unknown(MethodDesc m, IDepSink sink)
    {
        sink.Contribute(new Cell('u', m), Val.Bottom);
        DispatchFacts.UnknownReceiver(m, sink);
        int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', m, i), Val.Bottom);
    }

    /// <summary>An edge of this source to a method that the IR shows (the solve's call graph has it): a call of a summary (Calls), a
    /// constructed type's edges, a slot's implementation, a type's initializer, the object marks' hooks. Every other reason (roots,
    /// replacements, reflection, lowering's needs, the native servers, preinit) is a caller the solve doesn't see: LoadPhase
    /// (Lower/ClosedPath.cs) makes its target an external root of the solve. The reasons are the literals below.</summary>
    internal static bool ReachFinds(string reason) => reason is "call" or "call the facts introduced" or "type edge" or "cctor" or "object marks"
        || reason.StartsWith("implementation on ", System.StringComparison.Ordinal);

    /// <summary>An instance method no way in has passed a receiver to yet: its `this` cell is Top.</summary>
    internal static bool NoReceiver(MethodDesc m, IFactView facts) => !m.Signature.IsStatic && facts.Value(new Cell('a', m, 0)).State == Val.S.Top;

    static readonly bool s_noReplacedReturns = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REPLACED_RETURNS") == "1";
    static readonly bool s_noReplacedSlots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REPLACED_SLOTS") == "1";
    static readonly bool s_noReplacedSlotSets = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REPLACED_SLOT_SETS") == "1";

    /// <summary>IL2NATIVE_CONSTANT_ARGS_BREAK=1 (test switch, the rule broken): a method whose address is taken (ldftn) is
    /// not counted as reached other than by the calls seen, so its arguments are the direct calls' alone.</summary>
    static readonly bool s_constantArgsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_CONSTANT_ARGS_BREAK") == "1";
    static readonly bool s_noThunkArgs = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_THUNK_ARGS") == "1";

    void Method(MethodDesc m, IFactView facts, IDepSink sink)
    {
        // (an intrinsic is expanded where it is called; its own body is never lowered: as the worklist)
        if (_host.LoweredInline(m)) { M4R(m, "inline-intrinsic"); sink.Contribute(new Cell('r', m), Val.Bottom); return; }
        // (a record's invoke thunk is called only through its table slot, by RuntimeMethodInfo.InternalInvoke and its kin, with
        // arguments no call holds: unknown, as a root's. Lowering makes the thunk for each listed member once the invoker is
        // reached (MemberRecords.InvokerReached), so the member's body runs with whatever Invoke passes; f449: string.ToUpper,
        // listed in string's record and invoked by the expression interpreter, had Top arguments and its ASCII path folded to
        // unreachable. IL2NATIVE_NO_THUNK_ARGS=1: not)
        if (!s_noThunkArgs && m is Il2Native.IL.Lower.ReflectionThunk) Unknown(m, sink);
        // (an instance method runs only on an object: while no way in has passed a receiver (`this` Top) its body cannot run, so
        // it is not evaluated; it is once the cell descends. A call on null passes Null and evaluates.
        // Lowering lowers such a method as a trap, Result.NoReceiver.)
        if (NoReceiver(m, facts)) { M4R(m, "noreceiver"); return; }
        // (the kept raw body, imported once (ME-B.1); not one: no IL, a substitution or a failed import, so no return fact, and callers
        // do not wait on a Top return forever)
        if (_host.Kept(m) is not { } kept || kept.SkeletonOf(_host) is not { } sk) { M4R(m, "nobody"); sink.Contribute(new Cell('r', m), Val.Bottom); return; }
        System.Threading.Interlocked.Increment(ref Evaluations);
        if (s_countEvaluations) EvaluationsOf.AddOrUpdate(m, 1, static (_, n) => n + 1);
        // (one evaluation: the constant propagation over the raw body under the facts as they stand, and the skeleton in the blocks it found
        // executable with the site rules: what the import directed by these facts would make, without making it (ME-B.2))
        long m4t = Il2Native.IL.Lower.IlCompiler.M4Dir != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var ev = Evaluation.Run(m, sk, _host.ProgramFacts, _view);
        if (m4t != 0) { long d = System.Diagnostics.Stopwatch.GetTimestamp() - m4t; M4Ticks.AddOrUpdate(m, d, (_, o) => o + d); M4Reason[m] = "eval"; }
        // (the evaluation kept, replacing the one before: the last one is the specialisation's solve, KeptBody.SetLast)
        kept.SetLast(ev.Sccp, ev.Facts);
        var s = ev.Summary;
        long tf = PL.Start();
        foreach (var f in Facets) f.Imported(m, ev, s, facts, sink);
        PL.End(PL.T.Facets, tf);
        // (a dispatch on an argument whose receiver is Top here (the argument's value narrowed by the types constructed under
        // its class: none) declares no slot use, yet lowering lowers the call as a dispatch all the same and asks for the slot's use
        // (DispatchFor). Each such site is listed (TopReceiverSlots), and its receiver's value is the site's cell: the meet over the evaluations,
        // so Top at the fixed point means Top in the specialised body, where the engine's step at the fixed point declares the use (Lower/Dependencies.cs FixedPointSteps))
        {
            // (the sites listed so far are a fact of the fixed point (ME-B.4): the method's own set cell, which only its evaluations add to, read
            // with no wake (it is this node's own output: its next evaluation reads what this one adds), then this evaluation's Top sites)
            var own = TopReceiverSitesOf(m);
            var sites = new List<TopReceiverSlot>(facts.Ask(own, static s => { var l = new List<TopReceiverSlot>(s.Count); foreach (TopReceiverSlot x in s) l.Add(x); return l; }, s_ownOutput));
            foreach (var (slot, arg, rv) in ev.Dispatches)
                if (rv.State == Val.S.Top)
                {
                    var site = new TopReceiverSlot(m, slot, arg);
                    if (!sites.Contains(site)) sites.Add(site);
                }
            if (sites.Count > 0)
            {
                // (a listed site this evaluation no longer has (its block not executable, or its call made direct): its cell is given a value, so the scan declares no use for it)
                foreach (var site in sites)
                {
                    sink.Add(own, site);
                    sink.Add(TopReceiverSlots, site);
                    bool present = false;
                    foreach (var (slot, arg, _) in ev.Dispatches) if (slot == site.Slot && arg == site.Arg) { present = true; break; }
                    if (!present) sink.Contribute(new Cell('x', site), Val.Bottom);
                }
                foreach (var (slot, arg, rv) in ev.Dispatches) if (rv.State != Val.S.Top) sink.Contribute(new Cell('x', new TopReceiverSlot(m, slot, arg)), rv);
            }
        }
        // (a called method's cells are never left Top: a declared call without arguments recorded here gets Bottom for each)
        // (the worker's scratch sets, cleared and not made again (R4))
        var met = t_met ??= [];
        met.Clear();
        foreach (var x in ev.Meets) met.Add(x.Callee);
        _summaries[m] = s;
        // (the calls of the body the facts would make, in the blocks its constant propagation found executable, and function pointers. A
        // helper a fact-guarded rule put in place of a call is a replacement (the idioms, the format lowering: ME-B.2's site rules), as is a
        // target the facts made a dispatch call directly (Devirt): "call the facts introduced".)
        var declared = t_declared ??= [];
        declared.Clear();
        foreach (var c in ev.Introduced)
        {
            if (!declared.Add(c)) continue;
            sink.Replacement(new MethodNode(c), "fact-guarded replacement");
            if (!met.Contains(c)) Unknown(c, sink);
        }
        foreach (var c in s.Calls)
        {
            if (!declared.Add(c)) continue;
            if (ev.FactCalls != null && ev.FactCalls.Contains(c)) sink.Replacement(new MethodNode(c), "call the facts introduced");
            else sink.Static(new MethodNode(c), "call");
            if (!met.Contains(c)) Unknown(c, sink);
        }
        foreach (var t in s.Initializes) sink.Static(new InitNode(t), "static use");
        foreach (var f in s.StaticsRead) sink.Static(new InitNode(f.OwningType), "static read");
        foreach (var f in s.StaticsWritten) sink.Static(new InitNode(f.OwningType), "static written");
        // (a class whose size is known at run time only is never made: universal lowering traps the body at entry, IlContext.UnmadeUniversalClass)
        foreach (var t in s.Constructs) if (!Il2Native.IL.Types.IlContext.UnmadeUniversalClass(t)) sink.Static(new ConstructedNode(t), "new");
        foreach (var slot in s.Slots)
            if (ev.SlotUses.Contains(slot))
                sink.Static(slot.HasInstantiation && !slot.IsGenericMethodDefinition ? new GvmUseNode(slot.GetMethodDefinition(), slot.Instantiation) : new SlotUseNode(slot), "callvirt");
        // (once a mark can be set, every destroy calls ObjectMarks.OnDestroy and a finalizable one OnFinalize: Solver.MarksReached)
        if (m.GetName() == "SetAt" && m.OwningType is MetadataType om && om.GetName() == "ObjectMarks" && om.GetNamespace() == "Il2Native.Runtime")
            foreach (var x in om.GetMethods()) if (x.GetName() is "OnDestroy" or "OnFinalize") { sink.Static(new MethodNode(x), "object marks"); Unknown(x, sink); }

        // (the facts: what ProgramFacts.Merge records, as contributions to the cells; the arguments of the body the facts would make)
        foreach (var (c, args) in ev.Meets)
            for (int i = 0; i < args.Length; i++) sink.Contribute(new Cell('a', c, i), args[i]);
        // (each dispatch's arguments, for the slot's implementations: DispatchFacts, values')
        DispatchFacts.Contribute(s, ev.Sites, ev.Facts?.Receivers, sink);
        // (a P/Invoke the runtime serves: the server is called with the call's arguments, and its return is the call's;
        // ProgramFacts.Merge's native facts, on in the engine)
        if (_host.ProgramFacts.Native is { } native)
            foreach (var (c, args) in ev.Meets)
                if (ProgramFacts.Opaque(c) && native(c) is { } nt && !ProgramFacts.Opaque(nt) && nt.Signature.Length == c.Signature.Length && nt.Signature.IsStatic == c.Signature.IsStatic)
                {
                    sink.Static(new MethodNode(nt), "native server of " + c);
                    for (int i = 0; i < args.Length; i++) sink.Contribute(new Cell('a', nt, i), args[i]);
                }
        foreach (var (f, v, address) in s.FieldStores) sink.Contribute(new Cell('f', f), address ? Val.Bottom : v);
        foreach (var f in s.StaticsWritten)
        {
            sink.Contribute(new Cell('w', f), Val.Bottom);
            sink.Contribute(new Cell('w', f.GetTypicalFieldDefinition()), Val.Bottom);
        }
        if (!s_constantArgsBreak) foreach (var fm in s.FunctionPointers) Unknown(fm, sink);
        foreach (var t in s.Aliased) sink.Add(RoundFacts.AliasedCell, t);
        sink.Contribute(new Cell('r', m), s.Return ?? Val.Bottom);
        sink.Contribute(new Cell('h', m), Val.Bottom);
        // (an intrinsic expanded where it is called is never a MethodNode: its return fact is Bottom, so a caller's code after
        // the call does not wait on a Top return forever)
        foreach (var x in s.Intrinsics) sink.Contribute(new Cell('r', x), Val.Bottom);
        // (a delegate's Invoke is runtime-implemented and never a node either (a call of it calls whatever the delegate holds):
        // its return fact is Bottom, as the rounds read a return no import gave; left Top, a caller that returns what the
        // delegate returns would fold to its other returns, MethodBaseInvoker.InvokeWithNoArgs to null)
        // (a call a fact-guarded rule replaced: its return is Bottom, as no node may have evaluated it while every call was replaced;
        // left Top, the call that comes back once the guard fails would make the code after it not executable, a lost
        // dependency, StreamWriter.Flush's after the console idiom's _isThrowException went 0 to 0..1; IL2NATIVE_NO_REPLACED_RETURNS=1: not)
        if (!s_noReplacedReturns) foreach (var x in s.ReplacedCalls) sink.Contribute(new Cell('r', x), Val.Bottom);
        // (a virtual call a fact-guarded rule replaced keeps its slot's use declared while the rule holds: when the guard fails, the
        // stock call that comes back devirtualizes over the slot's implementations; with none declared its read finds none, NoWay
        // prunes the code after it, and the node loses dependencies it had (f794's StreamWriter.Flush after the console idiom's
        // _isThrowException went 0 to 0..1). Lead 003729, option (a): a guard that reads the slot cannot stay monotone (c).
        // IL2NATIVE_NO_REPLACED_SLOTS=1: not)
        // (the slot's implementations are needed as facts only, for the read of the stock call that comes back: a slot set, which marks
        // none of them. A slot use marked the stock encoder's whole path live while the rule held, 39 KB of hello. A generic virtual
        // slot keeps its use. IL2NATIVE_NO_REPLACED_SLOT_SETS=1: a slot use, as lead 003729 wrote it)
        if (!s_noReplacedSlots)
            foreach (var x in s.ReplacedSlots)
                sink.Static(x.HasInstantiation && !x.IsGenericMethodDefinition ? new GvmUseNode(x.GetMethodDefinition(), x.Instantiation)
                    : s_noReplacedSlotSets ? new SlotUseNode(x) : new SlotSetNode(x), "slot of a replaced call");
        foreach (var dt in s.DelegateInvokes)
            foreach (var x in dt.GetMethods())
                if (Il2Native.IL.Lower.IlCompiler.IsDelegateInvoke(x)) sink.Contribute(new Cell('r', x), Val.Bottom);
    }

    [ThreadStatic] static HashSet<MethodDesc>? t_met, t_declared;

    void Constructed(TypeDesc t, IDepSink sink)
    {
        sink.Add(AllConstructed, t);
        for (TypeDesc? b = t; b != null; b = b.BaseType) sink.Add(new Cell('c', b), t);
        foreach (var i in t.RuntimeInterfaces) sink.Add(new Cell('c', i), t);
        foreach (var m in _host.TypeEdges(t)) { sink.Static(new MethodNode(m), "type edge"); Unknown(m, sink); }
    }

    // (a slot's implementations found so far and how far into the constructed list it looked: the list only grows, so the
    // next processing looks at the new types only, and declares the ones before again)
    // (keyed by the node (a slot use, a slot set, a generic virtual use of one slot are three nodes): a node is processed by one worker at a
    // time, in batches one after the other, so its entry is its own; the value is a function of the set's prefix, which grows in order)
    readonly ConcurrentDictionary<DepNode, (int UpTo, List<(TypeDesc Type, MethodDesc Impl)> Impls)> _slots = new();
    // (the constructed list's copy and the dispatch index over it, shared by every slot node: a cache of a function of the set's prefix, under
    // _constructed's lock; every worker of a batch asks with the same prefix (the cells do not change in a batch))
    readonly List<TypeDesc> _constructed = [];
    int _constructedCount;
    Il2Native.IL.Lower.DispatchIndex? _index;

    static readonly bool s_noCanonSlots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CANON_SLOTS") == "1";

    /// <summary>A canonical slot's implementations on an exact type: the slot on each of its bases (interfaces, for an interface
    /// owner) of the owner's definition and canonical form (Memory/Solver.cs CanonDispatch's rule).</summary>
    List<MethodDesc> CanonImpls(TypeDesc x, MethodDesc slot, InstantiatedType owner)
    {
        var r = new List<MethodDesc>();
        if (x.IsCanonicalSubtype(CanonicalFormKind.Any)) return r;
        var kind = owner.IsCanonicalSubtype(CanonicalFormKind.Universal) ? CanonicalFormKind.Universal : CanonicalFormKind.Specific;
        var def = owner.GetTypeDefinition();
        var canon = owner.ConvertToCanonForm(kind);
        void Try(TypeDesc c)
        {
            if (c is not InstantiatedType it || c == owner || c.GetTypeDefinition() != def || c.ConvertToCanonForm(kind) != canon) return;
            var sl = c.Context.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), it);
            if (slot.HasInstantiation) sl = c.Context.GetInstantiatedMethod(sl, slot.Instantiation);
            if (_host.Resolve(x, sl) is { } m && !r.Contains(m)) r.Add(m);
        }
        if (owner.IsInterface) foreach (var i in x.RuntimeInterfaces) Try(i);
        else for (var b = x.BaseType; b != null; b = b.BaseType) Try(b);
        return r;
    }

    /// <summary>The slot's owner casts only from the types that have it as a base or an interface (Constructed's cell 'c' of it): not a
    /// canonical owner (CanonImpls looks at every type), not an owner with a variant parameter (an IEnumerable&lt;object&gt; from a
    /// List&lt;string&gt;, a Func&lt;object&gt; from a Func&lt;string&gt;), not an array's generic interface (an IList&lt;object&gt; from a
    /// string[]).</summary>
    static bool NarrowOwner(TypeDesc owner)
    {
        if (owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        if (owner is not InstantiatedType it) return true;
        var def = (MetadataType)it.GetTypeDefinition();
        foreach (var p in def.Instantiation) if (p is GenericParameterDesc { Variance: not GenericVariance.None }) return false;
        return !(def.Module == def.Context.SystemModule && def.GetNamespace() == "System.Collections.Generic"
            && def.GetName() is "IList`1" or "ICollection`1" or "IEnumerable`1" or "IReadOnlyList`1" or "IReadOnlyCollection`1");
    }

    void Slot(DepNode node, MethodDesc slot, IFactView facts, IDepSink sink, bool use = true)
    {
        if (!_slots.TryGetValue(node, out var st)) st = (0, []);
        // (narrow wakes, ME-B.2: the types constructed under the owner, so a slot use wakes on a type that may dispatch to it only. The
        // set only grows, in order: the next processing looks at the new types only. IL2NATIVE_NO_NARROW_SLOTS=1: every constructed type)
        if (!s_noNarrowSlots && NarrowOwner(slot.OwningType))
        {
            var under = facts.Set(new Cell('c', slot.OwningType));
            int un = under.Count;
            if (st.UpTo < un)
            {
                int k = 0;
                foreach (TypeDesc t in under)
                {
                    if (k++ < st.UpTo) continue;
                    if (k > un) break;
                    if (_host.Resolve(t, slot) is { } impl) st.Impls.Add((t, impl));
                }
                st = (un, st.Impls);
                _slots[node] = st;
            }
            SlotImpls(slot, st.Impls, facts, sink, use);
            return;
        }
        var all = facts.Set(AllConstructed);
        int n = all.Count;
        if (st.UpTo < n)
        {
            // (the copy and its index brought up to n once, under the lock, by the first processing of the batch that asks; the others of
            // the batch ask with the same n (the cells do not change in a batch) and read them without the lock: the index's reads
            // (DispatchIndex.Synced) write nothing. Before (ME-R4.19), every slot's candidates were found under the lock, f449's second
            // most contended lock)
            if (System.Threading.Volatile.Read(ref _constructedCount) < n)
                lock (_constructed)
                {
                    if (_constructed.Count < n)
                    {
                        int skip = _constructed.Count, k = 0;
                        foreach (TypeDesc t in all) { if (k >= n) break; if (k++ >= skip) _constructed.Add(t); }
                    }
                    _index ??= new Il2Native.IL.Lower.DispatchIndex(_host.DispatchDefs);
                    _index.Complete(_constructed);
                    System.Threading.Volatile.Write(ref _constructedCount, _constructed.Count);
                }
            var candidates = _index!.Synced(_constructed, slot.OwningType, st.UpTo, n);
            HashSet<TypeDesc>? found = null;
            foreach (int i in candidates)
                if (_host.Resolve(_constructed[i], slot) is { } impl) { st.Impls.Add((_constructed[i], impl)); (found ??= []).Add(_constructed[i]); }
            // (a slot whose owner is canonical (shared code's Base<__Canon>.Hit, ISink<__Canon>.Put) is called on objects of exact
            // types (Sub<R3>) that no CanCastTo takes to it: the slot as each of the type's own bases or interfaces with the same
            // canonical form has it, as the memory solve takes it (Memory/Solver.cs CanonDispatch; f598: the calls had no
            // implementations, their returns were folded and long.ToString read its small-number table out of range).
            // IL2NATIVE_NO_CANON_SLOTS=1: not)
            if (!s_noCanonSlots && slot.OwningType is InstantiatedType ow && ow.IsCanonicalSubtype(CanonicalFormKind.Any))
                for (int i = st.UpTo; i < n; i++)
                    if (found == null || !found.Contains(_constructed[i]))
                        foreach (var impl in CanonImpls(_constructed[i], slot, ow)) st.Impls.Add((_constructed[i], impl));
            st = (n, st.Impls);
            _slots[node] = st;
        }
        SlotImpls(slot, st.Impls, facts, sink, use);
    }

    /// <summary>A slot implementation's reason, "implementation on " and the type, made once per type.</summary>
    readonly ConcurrentDictionary<TypeDesc, string> _implOn = new();
    static readonly Func<TypeDesc, string> s_implOn = static t => "implementation on " + t;
    static readonly bool s_noNarrowSlots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_NARROW_SLOTS") == "1";

    void SlotImpls(MethodDesc slot, List<(TypeDesc Type, MethodDesc Impl)> impls, IFactView facts, IDepSink sink, bool use)
    {
        foreach (var (t, impl) in impls)
        {
            // (a slot set: the implementations as facts only, nothing calls them through it)
            if (!use) { sink.Add(new Cell('i', slot), impl); continue; }
            sink.Static(new MethodNode(impl), _implOn.GetOrAdd(t, s_implOn));
            sink.Add(new Cell('i', slot), impl);
            // (the calls' arguments while every dispatch of the slot is a call the imports saw: DispatchFacts, values')
            if (DispatchFacts.Arguments(slot, impl, t, facts, sink)) sink.Contribute(new Cell('u', impl), Val.Bottom);
            else Unknown(impl, sink);
        }
    }

    void Init(TypeDesc t, IDepSink sink)
    {
        if (t is not MetadataType { HasStaticConstructor: true } mt || mt.GetStaticConstructor() is not { } cctor) return;
        if (_host.Preinit(mt) is { } pre)
        {
            // (the objects it leaves and their stores are there whether or not it runs at compile time in the end: declared
            // always, so the dependencies only grow when a store below makes it run after all)
            foreach (var o in pre.Objects) sink.Static(new ConstructedNode(o), "preinitialized by " + mt);
            foreach (var (f, v) in pre.Stores) sink.Contribute(new Cell('f', f), v);
            // (refused since, or a reference static it sets that reached code also writes: it runs at run time after all)
            bool written = pre.Refused;
            if (!written) foreach (var (f, counted) in pre.Statics) if (counted && _view.Written(f)) { written = true; break; }
            if (!written) return;
        }
        sink.Static(new MethodNode(cctor), "cctor");
        Unknown(cctor, sink);
    }

    /// <summary>IL2NATIVE_DATAFLOW=1: the program reached by the engine from the compiler's roots, beside today's rounds, which
    /// still make the module (piece needs switches lowering over). Prints what it marked and how long it took;
    /// IL2NATIVE_DATAFLOW_GRAPH=file writes the graph. sources: the other pieces' sources, after this one; facets: their
    /// additions to each import, in order. options: the engine's, as given (the tests'); else from the
    /// environment, a violation counted rather than thrown.</summary>
    public static Result Probe(IReachHost host, IEnumerable<MethodDesc> roots, IEnumerable<IDependencySource>? sources = null, IEnumerable<IImportFacet>? facets = null, EngineOptions? options = null)
    {
        var sw = Stopwatch.StartNew();
        var h = (IDataflowHost)host;
        MethodDesc? firstRoot = null;
        foreach (var m in roots) { firstRoot = m; break; }
        var rootList = new List<MethodDesc>();
        var rootSet = new HashSet<MethodDesc>();
        foreach (var m in h.Roots(firstRoot)) if (rootSet.Add(m)) rootList.Add(m);
        foreach (var m in roots) if (rootSet.Add(m)) rootList.Add(m);
        var src = new MethodSource(h, rootList);
        if (facets != null) src.Facets.AddRange(facets);
        var o = options ?? new EngineOptions();
        // (the probe's module is still the rounds': a violation is counted and named, not a failed compile, until lowering reads
        // the engine (piece needs); IL2NATIVE_DATAFLOW_CHECK=log prints each)
        if (options == null && o.Check) { o.CheckLog = true; o.CheckPrint = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK") == "log"; }
        var e = new Engine([src, .. sources ?? []], o);
        e.Root(new RootNode("program"), "roots");
        var r = e.Run();
        int methods = 0, constructedTypes = 0, slotUses = 0, initNodes = 0, liveMethods = 0;
        foreach (var n in e.MarkedNodes)
            switch (n)
            {
                case MethodNode: methods++; break;
                case ConstructedNode: constructedTypes++; break;
                case SlotUseNode: slotUses++; break;
                case InitNode: initNodes++; break;
            }
        foreach (var n in r.LiveNodes) if (n is MethodNode) liveMethods++;
        Console.Error.WriteLine($"dataflow: {methods} methods ({liveMethods} live), {constructedTypes} constructed types, {slotUses} slots, {initNodes} initializers marked; {h.KeptBodies.RawImports} raw imports, {src.Evaluations} evaluations, {e.Processed} processed, {e.Redone} redone, {e.Cutoffs} cut off, {e.Batches} batches{(o.Check ? $", {e.ViolationsOf.Count} nodes not monotone, {e.ValueRises} value rises" : "")}; {sw.ElapsedMilliseconds} ms");
        if (e.ViolationsOf.Count > 0) Console.Error.WriteLine("dataflow: not monotone: " + string.Join("; ", e.ViolationsOf.GetRange(0, Math.Min(20, e.ViolationsOf.Count))) + (e.ViolationsOf.Count > 20 ? "; ..." : ""));
        // (IL2NATIVE_DATAFLOW_READS=text: each marked node whose name contains text, its arguments' cells and its last reads)
        if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_READS") is { Length: > 0 } rt)
            foreach (var n in r.Nodes)
                if (n.ToString()!.Contains(rt, StringComparison.Ordinal))
                {
                    var argTexts = new List<string>();
                    if (n is MethodNode { Method: var mm })
                        for (int i = 0; i < mm.Signature.Length + (mm.Signature.IsStatic ? 0 : 1); i++) argTexts.Add(r.Value(new Cell('a', mm, i)).ToString());
                    var args = string.Join(", ", argTexts);
                    Console.Error.WriteLine($"dataflow reads: {n}{(r.IsLive(n) ? "" : " (not live)")} args({args}) :: {string.Join(" | ", r.Reads(n))}");
                }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_GRAPH") is { Length: > 0 } g)
        {
            using var w = new System.IO.StreamWriter(g);
            r.WriteGraph(w);
        }
        return r;
    }
}

/// <summary>A dispatch of a final body on its argument <paramref name="Arg"/>, a receiver the import's constant propagation has Top
/// (MethodSource.TopReceiverSlots).</summary>
public sealed record TopReceiverSlot(MethodDesc Method, MethodDesc Slot, int Arg);
