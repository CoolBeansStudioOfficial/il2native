#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Native.IL.Memory;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Ir;

/// <summary>The IR inliner, after the solve, on planned bodies (with
/// Memory/Canon.cs).
///
/// How a step works:
///   - the caller's plan is taken out of its body (Strip: the Retain and Release nodes go, Node.Moves is cleared);
///   - the callee's body (imported afresh through the frozen callback, its plan stripped the same way) is spliced in
///     at every chosen site of one level: the call's block is split, the callee's arguments become the caller's
///     values, its returns branch to the rest of the block (a phi joins several);
///   - Canon.Run plans the caller again. So the result is OSSA by construction, and the counts the callee spent on
///     its own arguments (the entry retain and the release at its last use) are gone: the planner sees the caller's
///     value, which the caller keeps across the inlined code.
/// A callee's prototype is closed under inlining: its own small callees are spliced into it once, by the same rules
/// and within its own budget. So one Step does the whole caller, and the caller is planned again once. The InlineSite
/// returned is the first site. A recursive callee gets no prototype while its own is being made, so a cycle is never
/// inlined into itself.
///
/// What keeps behaviour identical:
///   - Stack traces (SPEC 4.2). They are frames from the PDB (Lower/DebugInfo.cs), and lowering has no per-node
///     inline scope yet. So a callee is inlined only when a trace can never show its frame, or when no exception can
///     leave it and nothing in it can take a trace. The first case is a hidden frame: [StackTraceHidden] on it or a
///     type around it, or a type of Il2Native.Runtime. The second case means it makes no call that may throw, and has
///     no throwing operation (a dereference of anything but this, an index, a cast, a division, an overflow check, a
///     throw, a static of a type with a .cctor). Every inlined node takes the call's IL offset, so its line is the
///     call's line.
///   - callvirt's null check: .NET throws at the call, before the callee runs. The site is inlined only when the
///     receiver is known not null (made right there), or when the callee's first effect is a dereference of this.
///     That dereference throws the same NullReferenceException at the same position.
///   - Static constructors: a callee whose call would trigger one (ECMA-335 II.10.5.3.1, Statics.CctorCheckForCall)
///     is not inlined. Static field accesses keep their own checks in lowering.
///   - Exception regions, filters, struct arguments, byrefs and pinned locals:
///     - a callee with regions of its own, variables (pinned locals and locals in the frame are variables) or localloc
///       is not inlined;
///     - struct arguments and results: a struct with no references in it, which
///       holds no counts. A struct argument is the address of the caller's copy, the callee's own: a callee that
///       only reads it (its variable read whole, or its address read by ldfld; StructReads.cs) reads the caller's
///       value instead, which nothing writes while the inlined body runs (a struct value's copy is written only where
///       it is made). A callee that writes its parameter, or lets its address go anywhere else, is not inlined. A
///       struct result is the returned value, a struct value of the caller's;
///     - a call site inside a filter is not inlined;
///     - an inlined body inside a try, a catch or a finally becomes part of that region, so its exceptions go to the
///       caller's handlers as the callee's frame would have passed them on;
///     - byref values are ordinary SSA values: the re-plan finds their bases (Ownership.FindBases).
///   - [MethodImpl(NoInlining)], synchronized methods, methods that observe lifetimes, intrinsics lowering expands,
///     and recursion are never inlined.
///
/// Devirtualization: a virtual or interface call whose receiver is an object made in the same body has exactly one
/// target (ProgramSolution.CallTargets). Wider target sets are not used: the solution's constructed types come from
/// the IR only, and lowering's late imports can construct more.
///
/// Size (deterministic): a callee of at most Budget nodes after its plan is stripped (arguments and branches not
/// counted, its nested callees included); twice that for [AggressiveInlining]. Per caller: at most
/// max(MinGrowth, the caller's own size) nodes added in all.
///
/// Switches:
///   - IL2NATIVE_NO_IR_INLINE=1: none (Pipeline.Inline);
///   - IL2NATIVE_INLINE_BUDGET=n: the size budget;
///   - IL2NATIVE_INLINE_TRACE=1: each inlined site on stderr ("inline: caller <- callee").</summary>
public static class Inline
{
    /// <summary>The size budget in IR nodes (the old front end's figure); a target.</summary>
    public const int Budget = 24;

    const int MinGrowth = 64;
    /// <summary>IL bytes per budgeted node above which a callee is not imported to be measured.</summary>
    const int ILBytesPerNode = 6;

    static readonly int s_budget = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_BUDGET"), out var b) ? b : Budget;
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_TRACE") == "1";
    static readonly bool s_valRootTrace = Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_VALROOT_TRACE") == "1";
    static readonly int s_limit = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_LIMIT"), out var lim) ? lim : int.MaxValue;
    /// <summary>IL2NATIVE_INLINE_SKIP=a;b: a call site whose "caller <- callee" text (as IL2NATIVE_INLINE_TRACE shows it) contains one of the parts is not inlined (a bisection aid).</summary>
    static readonly string[]? s_skip = Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_SKIP") is { Length: > 0 } sk ? sk.Split(';') : null;
    static readonly bool s_inCctor = Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_CCTOR") == "1";

    /// <summary>Sites inlined since the process started (all compilations).</summary>
    public static int SitesInlined;

    /// <summary>IL2NATIVE_INLINE_TIMES=1: the time in Step, in making prototypes (the callee callback's import and plan
    /// included) and in Canon's re-plan, printed at exit.</summary>
    internal static readonly System.Diagnostics.Stopwatch StepClock = new(), ProtoClock = new(), CanonClock = new();
    static readonly bool s_times = Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_TIMES") == "1";
    static int s_imported, s_kept, s_asked;
    static Inline()
    {
        if (s_times)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(
                $"inline times: step {StepClock.ElapsedMilliseconds} ms (prototypes {ProtoClock.ElapsedMilliseconds} ms), canon {CanonClock.ElapsedMilliseconds} ms, {SitesInlined} sites; prototypes asked {s_asked}, imported {s_imported}, kept {s_kept}");
    }

    /// <summary>The facts the callee's own plan had for a node, carried to its copy in the caller (null: a node the
    /// splice made, or one of the caller's own). Plan.Build can start from them: they hold inside the callee
    /// whatever the caller is.</summary>
    public sealed record SourceFact(OwnFact Own, AllocKind Alloc, LoadKind Load, StoreKind Store, Memory.AccessKind Access, ArgConv[]? Args, Variant Callee);

    /// <summary>A body's source facts (its table, FBody.Side).</summary>
    sealed class SourceFacts : Dictionary<FNode, SourceFact> { }

    /// <summary>The callee plan's facts for an inlined node of this body (null when none).</summary>
    public static SourceFact? SourceFactOf(FBody body, FNode n) =>
        body.Side<SourceFacts>() is { } d && d.TryGetValue(n, out var f) ? f : null;

    /// <summary>A pass after the splice rewrote the body's uses: each removed node's uses now go to its kept node
    /// (RedundantLoads: a second load of a field is the first). The callee plan's facts were proved for the callee's own
    /// uses of a node, so a kept node with more uses than its callee had has none of them any more (a load the callee
    /// borrowed for a test, now also the value a loop's phi carries on: c596), and neither has a fact rooted in a
    /// removed node. Plan.Build then decides those nodes from the caller's own analysis, as for a node of its own.</summary>
    public static void Rewired(FBody body, IReadOnlyDictionary<FNode, FNode> replaced)
    {
        if (replaced.Count == 0 || body.Side<SourceFacts>() is not { Count: > 0 } facts) return;
        var gone = new HashSet<int>();
        foreach (var (removed, kept) in replaced) { facts.Remove(removed); facts.Remove(kept); gone.Add(removed.Id); }
        var drop = new List<FNode>();
        foreach (var kv in facts) if (kv.Value.Own.Path is { Root: RootKind.Val } vp && gone.Contains(vp.Index)) drop.Add(kv.Key);
        foreach (var n in drop) facts.Remove(n);
    }

    /// <summary>Per caller plan: whether its step ran, and the methods inlined into it.</summary>
    sealed class State
    {
        public bool Done;
        /// <summary>The step before the plan found sites and did not take them (a candidate past the growth cap of the unplanned body, or the
        /// limit or skip switch): the step on the planned body may still take some (StepBeforePlan's refused).</summary>
        public bool Refused;
        /// <summary>Every method inlined into the caller (nested ones too), in first-inlined order.</summary>
        public readonly List<MethodDesc> Inlined = [];
        public readonly HashSet<MethodDesc> InlinedSet = [];
        public void Add(MethodDesc m) { if (InlinedSet.Add(m)) Inlined.Add(m); }
    }

    /// <summary>The methods inlined into this plan's body (each once, in the order first inlined). Their facts are
    /// the caller's now: lowering records each one's summary (ProgramFacts.Merge) as its own lowering would have, so
    /// the next round's facts still see their stores, calls and constants.</summary>
    public static IReadOnlyList<MethodDesc> InlinedInto(MethodPlan plan) => InlinedInto(plan.InlineState);

    /// <summary>InlinedInto of StepBeforePlan's state, before the plan that adopts it is made (null: nothing inlined).</summary>
    public static IReadOnlyList<MethodDesc> InlinedInto(object? state) => state is State st ? st.Inlined : [];

    /// <summary>A callee as it is spliced: its body with the plan stripped (copied per site), and what decides a site.</summary>
    sealed class Proto
    {
        public required FBody Body;
        public required MethodPlan Plan;
        public int Size;
        /// <summary>A trace never shows its frame.</summary>
        public bool Hidden;
        /// <summary>Its first effect on every path is a dereference of this (a reference): it raises callvirt's
        /// NullReferenceException where the call would.</summary>
        public bool FirstEffectDerefsThis;
        /// <summary>It dereferences this (a reference) somewhere: only safe when this is known not null.</summary>
        public bool DerefsThis;
        /// <summary>It may throw or take a trace other than by dereferencing this.</summary>
        public bool MayThrow;
        /// <summary>The source facts of the nodes its own nested inlining brought (the others: its plan's).</summary>
        public readonly Dictionary<FNode, SourceFact> Facts = new();
        /// <summary>The methods inlined into it, nested ones too.</summary>
        public readonly List<MethodDesc> Inlined = [];
    }

    static readonly ConditionalWeakTable<ProgramSolution, Dictionary<MethodDesc, Proto?>> s_protos = new();

    /// <summary>One inlining step on the caller's planned body: its call sites (in block and node order) are replaced
    /// by the callees' bodies, which <paramref name="callee"/> gives for the entry each site uses (null: not inlined).
    /// A callee's body is already closed under inlining (its own small callees are in it), so one step does the
    /// whole method: the next call returns null. Returns the first site, or null when nothing is inlined (the body is
    /// then unchanged). After a non-null result the body holds no plan: Canon.Run plans it again.</summary>
    public static InlineSite? Step(PlanContext ctx, MethodPlan plan, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee)
    {
        // (a late import is outside the solution: nothing is known of its calls)
        if (ctx.Summary is not { } own) return null;
        StepClock.Start();
        try { return StepCore(ctx, (State)(plan.InlineState ??= new State()), callee, own, whole: false); }
        finally { StepClock.Stop(); }
    }

    /// <summary>The step on the caller's body before it is planned, taken only when it is the step <see cref="Step"/> takes on the planned
    /// body: there are sites, and every candidate fits the growth cap of the body as it is (a plan adds nodes, so the planned body's cap is
    /// no smaller: its count and keeper nodes, its reloads). Then the caller plans the spliced body once (Phases.PlanMethod), where it
    /// planned the body, threw that plan away at the splice and planned the spliced body again; the plan it makes takes the returned
    /// state (<see cref="Adopt"/>), and Step on it returns null. Null when not taken: nothing is changed.
    /// <paramref name="refused"/>: null was returned with sites there (a candidate past the cap of the unplanned body, or the limit or skip
    /// switch), so the step on the planned body may still take some. False when the step was taken, and when the body has no site at all:
    /// then Step on the planned body takes none either, by the reading this step's equivalence already rests on (the planned body's
    /// candidates are the unplanned body's: a plan adds count nodes, reloads and the runtime's keeper calls, none of them a site).</summary>
    public static InlineSite? StepBeforePlan(PlanContext ctx, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee, out object? state, out bool refused)
    {
        state = null; refused = false;
        if (ctx.Summary is not { } own) return null;
        StepClock.Start();
        try
        {
            var st = new State();
            var site = StepCore(ctx, st, callee, own, whole: true);
            if (site != null) state = st;
            refused = st.Refused;
            return site;
        }
        finally { StepClock.Stop(); }
    }

    /// <summary>The plan made after <see cref="StepBeforePlan"/> takes its state: what was inlined, and the step done.</summary>
    public static void Adopt(MethodPlan plan, object state) => plan.InlineState = (State)state;

    /// <summary>One step; <paramref name="whole"/>: only when every candidate fits (else null, the body unchanged and the state not done).</summary>
    // (a method of its own: the closure over the site was made for every node StepCore looked at)
    static bool Skipped(MethodDesc caller, MethodDesc target) => s_skip!.Any(k => $"{caller} <- {target}".Contains(k));

    static InlineSite? StepCore(PlanContext ctx, State st, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee, MethodSummary own, bool whole)
    {
        // (a type initializer runs once: nothing to gain, and TimerQueue..cctor with CreateTimerQueues inlined leaves the timer
        // queues' objects live at the end of c127_everything_is_freed (a group-runtime path the call does not take): IL2NATIVE_INLINE_CCTOR=1 inlines in them)
        if (!s_inCctor && ctx.Method.Name.ToString() == ".cctor") return null;
        // (shared canonical code: a body whose lookups name `this` and the instance it runs for is not spliced into another; nor is another into it, where the lookups would read the wrong context)
        if ((ctx.Method.OwningType.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any) || ctx.Method.IsCanonicalMethod(Internal.TypeSystem.CanonicalFormKind.Any) || ctx.Method is Il2Native.IL.Lower.ReflectionThunk { Ctor: { } rtm } && rtm.IsCanonicalMethod(Internal.TypeSystem.CanonicalFormKind.Any))) return null;
        var body = ctx.Body;
        if (st.Done) return null;
        if (!whole) st.Done = true;
        var sites = new List<(FNode Call, MethodDesc Target, Proto P)>();
        int growth = 0, cap = Math.Max(MinGrowth, Size(body));
        foreach (var blk in body.Blocks)
        {
            if (InFilter(blk.Region)) continue;
            foreach (var n in blk.Code)
            {
                if (Candidate(ctx.Solution, own, ctx.Method, n, callee) is not { } c) continue;
                if (whole && (growth + c.P.Size > cap || s_limit != int.MaxValue || s_skip != null)) { st.Refused = true; return null; }
                if (growth + c.P.Size > cap) continue;
                if (SitesInlined + sites.Count >= s_limit) continue;
                if (s_skip != null && Skipped(ctx.Method, c.Target)) continue;
                growth += c.P.Size;
                sites.Add((n, c.Target, c.P));
            }
        }
        if (sites.Count == 0) return null;
        st.Done = true;
        if (s_trace) Console.Error.WriteLine($"strip: {ctx.Method} counts {body.Blocks.Sum(x => x.Code.Count(n => n.Op is Opc.Retain or Opc.Release))}");
        Strip(body);
        var facts = body.SideOrNew<SourceFacts>();
        var touched = new List<FBlock>();
        var replaced = new Dictionary<FNode, FNode>();
        (FBlock Head, FNode TailTerm)? first = null;
        foreach (var (call, target, p) in sites)
        {
            var site = Splice(body, call, p, facts, touched, replaced);
            first ??= site;
            st.Add(target);
            foreach (var m in p.Inlined) st.Add(m);
            System.Threading.Interlocked.Increment(ref SitesInlined);
            if (s_trace) Console.Error.WriteLine($"inline: {ctx.Method} <- {target}");
        }
        Finish(body, touched, replaced);
        var f = first!.Value;
        return new InlineSite(sites[0].Call, sites[0].Target, f.Head, f.TailTerm.Block);
    }

    /// <summary>A call node that may be inlined, with its target and the target's prototype (the site's own checks
    /// included; the size caps are the caller's).</summary>
    static (MethodDesc Target, Proto P)? Candidate(ProgramSolution sol, MethodSummary origin, MethodDesc caller, FNode n, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee, bool proto = false)
    {
        if (n.Op != Opc.Call || n.X is not MethodDesc m) return null;
        bool knownNonNull = n.ArgCount > 0 && (IsKnownNonNull(n.A[0]) || n.NonNullThis);
        if ((CallKind)n.Sub != CallKind.Direct)
        {
            // (devirtualized: the receiver is made right here, its type exact)
            if (n.ArgCount == 0 || n.A[0].Op != Opc.NewObj) return null;
            var targets = sol.CallTargets(n);
            if (targets.Count != 1) return null;
            m = targets[0];
        }
        if (m == caller || origin.Intrinsics.Contains(m)) return null;
        // (a prototype inlines no callee of its own call-graph component: which prototypes of a cycle hold which then does not depend on
        // the order they are asked in, and every prototype is made from those of lower components alone, MakeProtos)
        if (proto && SameComponent(sol, caller, m)) return null;
        // (an Interlocked or Volatile operation on a location: the call site checks the location for null, FunctionLowering.Call; a body inlined there would not)
        if (m.OwningType is MetadataType lot && lot.GetNamespace() == "System.Threading" && lot.GetName() is "Interlocked" or "Volatile" && m.Signature.Length > 0 && m.Signature[0].IsByRef) return null;
        if (ProtoOf(sol, m, callee) is not { } p) return null;
        if (!SiteFits(n, p, knownNonNull)) return null;
        return (m, p);
    }

    /// <summary>After the splices: the straight chains they made joined, the replaced calls' uses given their results,
    /// the blocks numbered again.</summary>
    static void Finish(FBody body, List<FBlock> touched, Dictionary<FNode, FNode> replaced)
    {
        // (a call's block with the callee's entry, a lone return's block with the rest of the call's block)
        var gone = new HashSet<FBlock>();
        foreach (var x in touched) if (!gone.Contains(x)) MergeChain(body, x, gone);
        if (gone.Count > 0) body.Blocks.RemoveAll(gone.Contains);
        if (replaced.Count > 0)
            foreach (var x in body.Blocks)
            {
                foreach (var n in x.Phis) Resolve(n, replaced);
                foreach (var n in x.Code) Resolve(n, replaced);
            }
        for (int i = 0; i < body.Blocks.Count; i++) { var bi = body.Blocks[i]; bi.Id = i; }
    }

    static void Resolve(FNode n, Dictionary<FNode, FNode> replaced)
    {
        for (int k = 0; k < n.ArgCount; k++)
            while (replaced.TryGetValue(n.A[k], out var r)) n.A.Set(k, r);
    }

    /// <summary>Takes a plan out of a body: its Retain and Release nodes, the keepers it inserted, and the Moves bits.</summary>
    internal static void Strip(FBody body)
    {
        foreach (var blk in body.Blocks)
        {
            // (the keepers the plan inserted go too: its Takes after calls, its Hold or HoldFrom before a return. A callee's Hold copied into its caller
            // was never taken: nothing there takes it, the holds went round the ring and pushed older ones out, whose arrays were freed early)
            blk.Code.RemoveAll(n => n.Op is Opc.Retain or Opc.Release || Il2Native.IL.Memory.Plan.IsInserted(n));
            foreach (var n in blk.Phis) n.Moves = 0;
            foreach (var n in blk.Code) n.Moves = 0;
        }
    }

    static int Size(FBody body)
    {
        int s = 0;
        foreach (var blk in body.Blocks)
        {
            s += blk.Phis.Count;
            foreach (var n in blk.Code) if (n.Op is not (Opc.Arg or Opc.Br or Opc.Retain or Opc.Release)) s++;
        }
        return s;
    }

    static bool InFilter(FRegion r)
    {
        for (; !r.IsNull; r = r.Parent) if (r.Kind == RegionKind.Filter) return true;
        return false;
    }

    /// <summary>A reference that cannot be null: an object made here (newobj, a box, a string literal).</summary>
    static bool IsKnownNonNull(FNode v) => v.Kind == VK.Ref && v.Op is Opc.NewObj or Opc.LdStr or Opc.Box
        && !(v.Op == Opc.Box && v.X is TypeDesc bt && (bt.IsNullable || bt == bt.Context.UniversalCanonType));

    static bool SiteFits(FNode call, Proto p, bool knownNonNull)
    {
        // (struct values: only those with no references, whose arguments the callee only reads: Shaped)
        if (call.Kind == VK.Struct && Kinds.Counted(call.Type!)) return false;
        // (a call's address result keeps the objects of its arguments to the result's last use, by Ownership's
        // rules for calls: a returned byref or pointer, and the runtime's integer addresses Rt.AddressOf, ArrayData and
        // StringData. Inlined, only the derivations the body shows would keep them: an object could be freed under
        // its address)
        if (call.Kind == VK.Ptr || IsAddressOf(p.Body.Method)) return false;
        var args = p.Body.Args;
        if (args.Count != call.ArgCount) return false;
        for (int i = 0; i < args.Count; i++)
        {
            // (a struct argument is the address of a copy in the callee: its variable, which it only reads)
            if (call.A[i].Kind == VK.Struct) { if (args[i].Kind != VK.Ptr || Kinds.Counted(call.A[i].Type!) || !HasArgVar(p.Body, i)) return false; }
            else if (call.A[i].Kind != args[i].Kind) return false;
        }
        bool refThis = args.Count > 0 && !p.Body.Method.Signature.IsStatic && args[0].Kind == VK.Ref;
        if (refThis && call.Ovf && !knownNonNull && !p.FirstEffectDerefsThis) return false;
        if (p.Hidden) return true;
        // (a `call` of an instance method can pass null: the callee's dereference throws in its own frame, which the
        // inline frame shows)
        if (p.DerefsThis && !(knownNonNull || call.Ovf)) return false;
        return true;
    }

    static bool HasArgVar(FBody b, int i) { for (int k = 0; k < b.VarCount; k++) if (b.Var(k).ArgIndex == i) return true; return false; }

    /// <summary>Ownership.IsAddressOf's methods: an int result that keeps its object as an address does.</summary>
    static bool IsAddressOf(MethodDesc m) => m.OwningType is MetadataType t && t.GetName() == "Rt" && t.GetNamespace() == "Il2Native.Runtime"
        && m.GetName() is "AddressOf" or "ArrayData" or "StringData";

    // ------------------------------------------------------------------ the callee

    /// <summary>Methods a and b are in one component of the solution's call graph (a method the graph does not number is its own).</summary>
    static bool SameComponent(ProgramSolution sol, MethodDesc a, MethodDesc b)
    {
        var g = sol.CallGraph;
        int ia = sol.Methods.IdOf(a), ib = sol.Methods.IdOf(b);
        return ia >= 0 && ib >= 0 && ia < g.Count && ib < g.Count && g.ComponentOf[ia] == g.ComponentOf[ib];
    }

    /// <summary>The solutions whose prototypes are all made (MakeProtos): a prototype not made then is none (read only in the jobs).</summary>
    static readonly ConditionalWeakTable<ProgramSolution, object> s_protosMade = new();

    /// <summary>Every prototype, made before the lowering jobs (ME-C.1): of each method of the call graph that has a caller (a method no
    /// call names is never a site's target), the components callees first, each component's members in id order. A prototype inlines no
    /// callee of its own component (Candidate), so each is made from those of lower components alone: the same prototypes in any order.
    /// The held bodies are copied here, before any job changes its own in place. Then the jobs only read them (ProtoOf).</summary>
    public static void MakeProtos(ProgramSolution sol, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee)
    {
        if (s_protosMade.TryGetValue(sol, out _)) return;
        var g = sol.CallGraph;
        var ids = sol.Methods;
        // (by the components' levels (CallGraph.Level): a component's prototypes read only those of its callee components, all of a lower
        // level, so one level's are made on the pool, each in its own job layer (the solution's memos read shared, filled apart, the key
        // table frozen, a set pool per worker, as a lowering job's plan) and with its nodes' hashes from its method's seed; a prototype asked
        // that is not made yet is an error (LevelOrder), never made on another thread's behalf)
        var levels = new List<List<int>>();
        for (int c = 0; c < g.Components.Length; c++)
            foreach (int i in g.Components[c])
            {
                if (g.Callers(i).Length == 0 && !g.SelfLoop(i)) continue;
                while (levels.Count <= g.Level[c]) levels.Add([]);
                levels[g.Level[c]].Add(i);
            }
        var preinited = PreinitedType;
        var view = Il2Native.IL.Reach.RoundFacts.Current;
        bool outer = !ProtoClock.IsRunning;
        if (outer) ProtoClock.Start();
        sol.Jobs(true);
        try
        {
            foreach (var level in levels)
            {
                // (a prototype whose making asks one the call graph does not place below it (a callee outside the graph) is made again
                // after the level, on this thread, in the level's order, as the serial making did: making that one on the way)
                var later = new bool[level.Count];
                Work.Each(level.Count, k => later[k] = !Make(ids[level[k]], true), per: 4);
                for (int k = 0; k < level.Count; k++) if (later[k]) Make(ids[level[k]], false);
            }
        }
        finally { sol.Jobs(false); if (outer) ProtoClock.Stop(); }
        s_protosMade.AddOrUpdate(sol, new object());

        // (one prototype, in its own job layer, its nodes' hashes from its method's seed; false: it asked one out of level order)
        bool Make(MethodDesc m, bool levelOrder)
        {
            var hadPre = PreinitedType; var hadView = Il2Native.IL.Reach.RoundFacts.Current;
            PreinitedType = preinited; Il2Native.IL.Reach.RoundFacts.Current = view; t_levelOrder = levelOrder; t_levelTop = m;
            Memory.JobLayer.Enter();
            int seq = HashSeq.Seed(unchecked(Il2Native.IL.Reach.ProgramFacts.SpecialisedSeed(m) * 31 + 977));
            var pm = S4Probe.Start();
            try { ProtoOf(sol, m, callee); S4Probe.EndProto(pm); return true; }
            catch (OutOfLevel) { return false; }
            finally
            {
                HashSeq.Restore(seq); Memory.JobLayer.Exit();
                PreinitedType = hadPre; Il2Native.IL.Reach.RoundFacts.Current = hadView; t_levelOrder = false; t_levelTop = null;
            }
        }
    }

    sealed class OutOfLevel : Exception { }

    /// <summary>Set while a level of MakeProtos is made on the pool: a prototype asked that is not made yet is out of level order.</summary>
    [ThreadStatic] static bool t_levelOrder;
    [ThreadStatic] static MethodDesc? t_levelTop;

    static Proto? ProtoOf(ProgramSolution sol, MethodDesc m, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee)
    {
        var cache = s_protos.GetValue(sol, _ => new());
        Proto? p;
        // (after MakeProtos, read only, with no lock: one not made is none, whatever the order of the jobs)
        if (s_protosMade.TryGetValue(sol, out _)) return cache.TryGetValue(m, out p) ? p : null;
        lock (cache) if (cache.TryGetValue(m, out p)) return p;
        // (MakeProtos' levels: a callee's prototype is of a lower level, made before; one that is not is not made here, on this thread's behalf)
        if (t_levelOrder && !ReferenceEquals(m, t_levelTop))
        {
            lock (cache) if (cache.TryGetValue(m, out p)) return p;
            throw new OutOfLevel();
        }
        System.Threading.Interlocked.Increment(ref s_asked);
        // (while it is made, a recursive request gets none: recursion is never inlined)
        lock (cache) cache[m] = null;
        bool outer = !ProtoClock.IsRunning;
        if (outer) ProtoClock.Start();
        try { p = MakeProto(sol, m, callee); }
        catch { lock (cache) cache.Remove(m); throw; } // (a failed make leaves no answer: the next request makes it again)
        finally { if (outer) ProtoClock.Stop(); }
        lock (cache) cache[m] = p;
        return p;
    }

    static Proto? MakeProto(ProgramSolution sol, MethodDesc m, Func<MethodDesc, Variant, (FBody Body, MethodPlan Plan)?> callee)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return null;
        if (em.IsNoInlining || em.IsSynchronized || em.IsPInvoke || em.IsInternalCall || em.IsRuntimeImplemented || em.IsAbstract) return null;
        if (TriggersCctor(m)) return null;
        if (sol.Summary(m) is not { } sum || sum.ObservesLifetime) return null;
        // (a part list's methods that add or remove an element: their calls are wrapped, where the owner is known)
        if (sol.GroupFacts is { } gfacts && gfacts.PartListTypes.Contains(m.OwningType) && PartListNames.Wrapped.Contains(m.GetName())) return null;
        int limit = em.IsAggressiveInlining ? 2 * s_budget : s_budget;
        // (a body whose IL is far longer than the budget is not imported to be measured: compile time. An IL
        // instruction makes at most one node, and the shortest take one byte, but most take more; ILBytesPerNode
        // bytes a node leaves room for what the import's decided branches remove)
        if (Internal.IL.EcmaMethodIL.Create(em) is { } il && il.GetILBytes().Length > ILBytesPerNode * limit) return null;
        // (the body the reach phase imported and keeps (frozen, ImportedMethod.Flat): copied and planned here; else through the callback.
        // Both are the import lowering would lower)
        FBody body;
        MethodPlan plan;
        if (sol.FlatBody(m) is { } held)
        {
            if (!Shaped(held) || Size(held) > limit) return null;
            body = Clone(held);
            // (only its ownership facts are read, by the callers it is spliced into: PlanContext.OwnOnly)
            S4Probe.Kind = 5;
            try { plan = Memory.Plan.Build(new PlanContext(m, body, sol, Variant.Entry) { OwnOnly = true }); } finally { S4Probe.Kind = 0; }
        }
        else
        {
            System.Threading.Interlocked.Increment(ref s_imported);
            if (callee(m, Variant.Entry) is not { } c) return null;
            body = c.Body; plan = c.Plan;
        }
        if (!Shaped(body)) return null;
        Strip(body);
        var entry = body.Blocks[0];
        if (entry.Preds.Count > 0 || entry.Phis.Count > 0) return null;
        if (!body.Blocks.Any(x => x.TermOrNull?.Op == Opc.Ret)) return null;
        var p = new Proto { Body = body, Plan = plan, Size = Size(body), Hidden = IsHiddenFrame(m) };
        if (p.Size > limit) return null;
        // its own callees, by the same rules, as long as it stays within its budget
        var touched = new List<FBlock>();
        var replaced = new Dictionary<FNode, FNode>();
        foreach (var blk in body.Blocks.ToList())
            foreach (var n in blk.Code.ToList())
            {
                if (Candidate(sol, sum, m, n, callee, proto: true) is not { } nc) continue;
                if (p.Size - 1 + nc.P.Size > limit) continue;
                p.Size += nc.P.Size - 1;
                Splice(body, n, nc.P, p.Facts, touched, replaced);
                if (!p.Inlined.Contains(nc.Target)) p.Inlined.Add(nc.Target);
                foreach (var x in nc.P.Inlined) if (!p.Inlined.Contains(x)) p.Inlined.Add(x);
            }
        Finish(body, touched, replaced);
        p.Size = Size(body);
        FNode? thisArg = !m.Signature.IsStatic && body.Args.Count > 0 && body.Args[0].Kind == VK.Ref ? body.Args[0] : null;
        foreach (var blk in body.Blocks)
            foreach (var n in blk.PhisThenCode())
            {
                if (n.Op is Opc.CatchVal or Opc.Leave or Opc.EndFinally or Opc.EndFilter or Opc.LocAlloc or Opc.Rethrow) return null;
                // (the returned value is the call's: of the return type's kind)
                if (n.Op == Opc.Ret && (n.ArgCount > 0 ? n.A[0].Kind != Kinds.Of(m.Signature.ReturnType) : !m.Signature.ReturnType.IsVoid)) return null;
                switch (Throws(sol, n, thisArg))
                {
                    case Effect.DerefThis: p.DerefsThis = true; break;
                    case Effect.MayThrow: p.MayThrow = true; break;
                }
            }
        // (a body that works on the int address of an object (Rt.AddressOf: Il2NativeArrays.GetLength): its arithmetic is not followed, so the object it reads would be released before the read once the body is part of its caller: a callee that may throw is inlined only with its own call keeping the object)
        if (p.MayThrow && body.Blocks.Any(bb => bb.Code.Any(Ownership.IsAddressOf))) return null;
        // (the runtime's own code and Array's, written for the old front end's lifetimes (raw addresses of objects, borrowed and
        // taken values): a callee of those that may throw is not inlined, as before inline frames: Array.GetValue of a reflected
        // array, r52_reflected_arrays checked)
        if (p.MayThrow && m.OwningType is MetadataType rto && (rto.GetNamespace().StartsWith("Il2Native.Runtime") || rto.GetNamespace() == "System" && rto.GetName() == "Array")) return null;
        if (thisArg is { } ta) p.FirstEffectDerefsThis = FirstEffectDerefsThis(body, ta, sol);
        System.Threading.Interlocked.Increment(ref s_kept);
        // (read only from here, by every job's splices: the arena goes back)
        body.Freeze();
        return p;
    }

    /// <summary>A body the splice can copy: no regions but its root, no localloc, and no variables but struct
    /// arguments it only reads.</summary>
    /// <summary>A body that calls Assembly.GetExecutingAssembly(): lowering answers it with the assembly of the method
    /// it is lowered in (Lower/Runtime2.cs), so the body is not spliced into another method, perhaps of another assembly.</summary>
    internal static bool CallsExecutingAssembly(FBody b)
    {
        foreach (var x in b.Blocks)
            foreach (var n in x.Code)
                if (n.Op == Opc.Call && n.X is MethodDesc m && IsExecutingAssembly(m)) return true;
        return false;
    }

    internal static bool IsExecutingAssembly(MethodDesc m) => m.GetName() == "GetExecutingAssembly" && m.Signature.Length == 0 && m.OwningType is MetadataType t
        && t.GetName() == "Assembly" && t.GetNamespace() == "System.Reflection" && t.Module == t.Context.SystemModule;

    static bool Shaped(FBody b)
    {
        if (b.Regions.Count > 1 || b.UsesLocAlloc || b.FiltersOnePass) return false;
        if (CallsExecutingAssembly(b)) return false;
        if (b.VarCount == 0) return true;
        for (int i = 0; i < b.VarCount; i++)
        {
            var v = b.Var(i);
            if (v.ArgIndex < 0 || v.Kind != VK.Struct || Kinds.Counted(v.Type)) return false;
        }
        // (each use of a variable: read whole, or its address the base of an ldfld and nothing else)
        foreach (var x in b.Blocks)
            foreach (var n in x.PhisThenCode())
            {
                if (n.Op == Opc.VarSt) return false;
                for (int k = 0; k < n.ArgCount; k++)
                    if (n.A[k].Op == Opc.LocA && !(n.Op == Opc.LdFld && k == 0)) return false;
            }
        return true;
    }

    /// <summary>The struct arguments' variables read in the callee's copy: the caller's values (VarLd and LocA of
    /// argument i, the copy at an address, become the struct value the call passes).</summary>
    static void StructArgs(FBody cb, List<FBlock> blocks, FNode call, Dictionary<FNode, FNode> subst, HashSet<FNode> gone)
    {
        if (cb.VarCount == 0) return;
        foreach (var x in blocks)
            foreach (var n in x.Code)
                if (n.Op is Opc.VarLd or Opc.LocA && cb.Var((int)n.I).ArgIndex is int ai and >= 0)
                {
                    subst[n] = call.A[ai];
                    gone.Add(n);
                }
    }

    /// <summary>A call of it runs a .cctor check (Statics.CctorCheckForCall).</summary>
    static bool TriggersCctor(MethodDesc m) =>
        !m.IsStaticConstructor && (m.Signature.IsStatic || m.IsConstructor || m.OwningType.IsValueType)
        && m.OwningType is MetadataType { IsBeforeFieldInit: false } t && t.GetStaticConstructor() != null && !Preinited(t)
        || m.IsStaticConstructor;

    /// <summary>The type's static constructor ran at compile time (Lower/Preinit): no check at its accesses, nothing to throw.
    /// Set by the compiler around the inliner (IL2NATIVE_NO_PREINIT_INLINE=1: not).</summary>
    [ThreadStatic] public static Func<TypeDesc, bool>? PreinitedType;
    static bool Preinited(TypeDesc t) => PreinitedType?.Invoke(t) ?? false;

    /// <summary>A frame no trace shows (DebugInfo.IsHiddenFrame).</summary>
    static bool IsHiddenFrame(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return true;
        if (m.OwningType.IsDelegate && m.GetName() == "Invoke") return true;
        if (em.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute")) return true;
        for (var t = (MetadataType?)em.OwningType; t != null; t = t.ContainingType)
        {
            if (t is EcmaType et && et.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute")) return true;
            if (t.ContainingType == null && t.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    enum Effect { None, DerefThis, MayThrow }

    /// <summary>Whether an operation can raise an exception or take a trace (lowering's checks: a reference's
    /// dereference checks null, an address's does not).</summary>
    static Effect Throws(ProgramSolution sol, FNode n, FNode? thisArg)
    {
        switch (n.Op)
        {
            case Opc.Const: case Opc.Arg: case Opc.LdNull: case Opc.LdStr: case Opc.Phi: case Opc.Cmp: case Opc.Un:
            case Opc.Br: case Opc.BrIf: case Opc.Switch: case Opc.Ret: case Opc.Retain: case Opc.Release:
            case Opc.IsInst: case Opc.Box: case Opc.SizeOf: case Opc.LdFtn: case Opc.LdInd: case Opc.StInd:
            case Opc.LdObj: case Opc.InitObj: case Opc.CpBlk: case Opc.InitBlk:
            case Opc.VarLd: case Opc.LocA: // (a struct argument's variable, read: Shaped)
                return n.Op is Opc.LdObj or Opc.InitObj or Opc.LdInd or Opc.StInd && n.ArgCount > 0 && n.A[0].Kind == VK.Ref ? Effect.MayThrow : Effect.None;
            case Opc.Bin:
                if (n.Ovf) return Effect.MayThrow;
                return (BinOp)n.Sub is BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn && n.Kind is VK.I32 or VK.I64 or VK.Ptr ? Effect.MayThrow : Effect.None;
            case Opc.Conv:
                return n.Ovf ? Effect.MayThrow : Effect.None;
            case Opc.LdFld: case Opc.StFld: case Opc.LdFldA:
                if (n.A[0].Kind != VK.Ref) return Effect.None;
                return n.A[0] == thisArg ? Effect.DerefThis : Effect.MayThrow;
            case Opc.LdSFld: case Opc.StSFld: case Opc.LdSFldA:
                return n.X is FieldDesc f && (f.OwningType.GetStaticConstructor() == null || Preinited(f.OwningType)) ? Effect.None : Effect.MayThrow;
            case Opc.NewObj when n.Kind == VK.Struct && n.X is MethodDesc ctor:
                // (a struct made by its constructor: a direct call on the new value's address)
                return TriggersCctor(ctor) || sol.Summary(ctor) is not { MayThrow: false, ObservesLifetime: false } ? Effect.MayThrow : Effect.None;
            case Opc.Call when n.X is MethodDesc t && (CallKind)n.Sub == CallKind.Direct:
                // (the local summary is enough: any call makes a summary MayThrow, so one that is not makes no calls, and its
                // solved facts are its own; reading them here does not start the whole-program solve)
                if (TriggersCctor(t) || sol.Summary(t) is not { MayThrow: false, ObservesLifetime: false }) return Effect.MayThrow;
                if (n.Ovf && n.ArgCount > 0 && n.A[0].Kind == VK.Ref) return n.A[0] == thisArg ? Effect.DerefThis : Effect.MayThrow;
                return Effect.None;
            default:
                return Effect.MayThrow;
        }
    }

    /// <summary>The first operation with an effect, on the straight path from the entry, is a dereference of this.</summary>
    static bool FirstEffectDerefsThis(FBody body, FNode thisArg, ProgramSolution sol)
    {
        var blk = body.Blocks[0];
        var seen = new HashSet<FBlock>();
        while (seen.Add(blk))
        {
            foreach (var n in blk.Code)
            {
                if (n.Op is Opc.LdFld or Opc.StFld or Opc.LdFldA && n.A[0] == thisArg) return true;
                if (n.Op == Opc.Call && (CallKind)n.Sub == CallKind.Direct && n.Ovf && n.ArgCount > 0 && n.A[0] == thisArg) return true;
                if (n.Op == Opc.Br) break;
                if (n.Op is Opc.Const or Opc.Arg or Opc.LdNull or Opc.LdStr or Opc.Cmp or Opc.Un) continue;
                if (n.Op == Opc.Bin && Throws(sol, n, null) == Effect.None) continue;
                if (n.Op == Opc.Conv && !n.Ovf) continue;
                return false;
            }
            if (blk.TermOrNull?.Op != Opc.Br || blk.Succs.Count != 1) return false;
            blk = blk.Succs[0];
        }
        return false;
    }

    // ------------------------------------------------------------------ the splice

    /// <summary>Puts a copy of the prototype's body in place of the call (the call's uses are recorded in
    /// <paramref name="replaced"/>, and Finish gives them the result). Returns the call's block and the terminator of
    /// the rest of it.</summary>
    static (FBlock, FNode) Splice(FBody body, FNode call, Proto p, Dictionary<FNode, SourceFact> facts, List<FBlock> touched, Dictionary<FNode, FNode> replaced)
    {
        var (cblocks, cargs, map) = CopyInto(body, p.Body);
        foreach (var (src, copy) in map)
            facts[copy] = p.Facts.TryGetValue(src, out var sf) ? sf
                : new SourceFact(p.Plan.Own[src], p.Plan.Allocs[src], p.Plan.Loads[src], p.Plan.Stores[src], p.Plan.Accesses[src], p.Plan.Args[src], p.Plan.Callees[src]);
        var blk = call.Block;
        int at = blk.Code.IndexOf(call);
        var region = blk.Region;
        // the rest of the call's block
        var tail = NewBlock(body, region);
        for (int i = at + 1; i < blk.Code.Count; i++) { var ci = blk.Code[i]; ci.Block = tail; tail.Code.Add(ci); }
        blk.Code.RemoveRange(at, blk.Code.Count - at);
        tail.Succs.AddRange(blk.Succs.ToArray());
        foreach (var s in Ownership.DistinctSuccs(blk)) for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == blk) s.Preds.Set(i, tail);
        blk.Succs.Clear();
        // the callee's blocks, in the call's region; its arguments are the call's operands
        var subst = new Dictionary<FNode, FNode>();
        for (int i = 0; i < cargs.Count; i++) subst[cargs[i]] = call.A[i];
        var gone = new HashSet<FNode>();
        StructArgs(p.Body, cblocks, call, subst, gone);
        var rets = new List<(FBlock, FNode?)>();
        // (the callee's frame, inside the call's own; the callee's nodes keep their IL offsets, in the callee)
        // (a callee that cannot throw by itself, whose only fault is a null this of a callvirt: .NET's JIT has inlined it, so a trace names the caller; it gets no frame)
        var frame = !p.MayThrow ? null : new InlineFrame(p.Body.Method, call.ILOffset, call.Inl);
        foreach (var x in cblocks)
        {
            x.Id = body.Blocks.Count; x.ILStart = -1; x.Region = region;
            region.Blocks.Add(x); body.Blocks.Add(x);
            x.Code.RemoveAll(n => n.Op == Opc.Arg || gone.Contains(n));
            foreach (var n in x.PhisThenCode())
            {
                n.Id = body.NextId();
                if (frame == null) { n.ILOffset = call.ILOffset; n.Inl = call.Inl; }
                else if (n.ILOffset >= 0) n.Inl = InlineFrame.Rebase(n.Inl, frame);
                for (int k = 0; k < n.ArgCount; k++) if (subst.TryGetValue(n.A[k], out var r)) n.A.Set(k, r);
            }
            if (x.TermOrNull is { Op: Opc.Ret } ret)
            {
                rets.Add((x, ret.ArgCount > 0 ? ret.A[0] : null));
                x.Code.Set(x.Code.Count - 1, body.Make(Opc.Br, VK.Void, x, default, call.ILOffset, call.Inl));
                x.Succs.Clear(); x.Succs.Add(tail); tail.Preds.Add(x);
            }
        }
        // (a callee fact whose borrow is rooted in a value (BorrowPath Val: a node's Id) names the callee's own node: its copy now has
        // another Id, and the old number would name some node of the caller's body, whose root the plan would then keep alive
        // and release as the borrow's: c082_parent_links with inline frames. The root's copy, or no borrow from the callee)
        var copyOfId = new Dictionary<int, FNode>();
        foreach (var (src, copy) in map) copyOfId[src.Id] = copy;
        foreach (var (src, copy) in map)
            if (facts.TryGetValue(copy, out var sf0) && sf0.Own.Path is { Root: RootKind.Val } vp)
            {
                if (s_valRootTrace) Console.Error.WriteLine($"inline: val-rooted fact of {p.Body.Method} node {src.Op} (root id {vp.Index} -> {(copyOfId.TryGetValue(vp.Index, out var rr) ? rr.Id.ToString() : "none")}, may throw {p.MayThrow})");
                facts[copy] = sf0 with { Own = copyOfId.TryGetValue(vp.Index, out var rc) ? new OwnFact(sf0.Own.Kind, new BorrowPath(RootKind.Val, rc.Id, vp.Steps)) : new OwnFact(OwnKind.Owned, null) };
            }
            // (a Next borrow names the callee's next operation by Id as well: the caller's plan finds the shape again in its
            // own Kinds and never starts from it, Plan.Kinds' carry-over; the fact goes, so no stale Id stays)
            else if (facts.TryGetValue(copy, out var sf1) && sf1.Own.Path is { Root: RootKind.Next })
                facts[copy] = sf1 with { Own = new OwnFact(OwnKind.Owned, null) };
        // the call's block branches into the callee's entry
        var entry = cblocks[0];
        blk.Code.Add(body.Make(Opc.Br, VK.Void, blk, default, call.ILOffset, call.Inl));
        blk.Succs.Add(entry); entry.Preds.Add(blk);
        touched.Add(blk);
        foreach (var (rb, _) in rets) touched.Add(rb);
        // the result: the one returned value, or a phi of them
        if (call.HasValue)
        {
            FNode result;
            if (rets.Count == 1) result = rets[0].Item2!.Value;
            else
            {
                result = body.Make(Opc.Phi, call.Kind, tail, rets.Select(r => r.Item2!.Value).ToArray(), call.ILOffset, call.Inl, call.SType, call.Type);
                tail.Phis.Add(result);
            }
            replaced[call] = result;
        }
        return (blk, tail.Code[^1]);
    }

    /// <summary>Joins a block and its successor while the block ends in a branch to a block that only it reaches, in
    /// the same region, with no phis and not a region's entry.</summary>
    static void MergeChain(FBody body, FBlock a, HashSet<FBlock> gone)
    {
        while (a.TermOrNull is { Op: Opc.Br } && a.Succs.Count == 1)
        {
            var b = a.Succs[0];
            if (b == a || b.Preds.Count != 1 || b.Phis.Count > 0 || b.Region != a.Region || b == body.Blocks[0]) return;
            foreach (var r in body.Regions) if (r.Entry == b) return;
            a.Code.RemoveAt(a.Code.Count - 1);
            foreach (var n in b.Code) { n.Block = a; a.Code.Add(n); }
            a.Succs.Clear(); a.Succs.AddRange(b.Succs.ToArray());
            foreach (var s in Ownership.DistinctSuccs(b)) for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == b) s.Preds.Set(i, a);
            gone.Add(b); b.Region.Blocks.Remove(b);
        }
    }

    static FBlock NewBlock(FBody body, FRegion region)
    {
        var x = body.NewBlock(body.Blocks.Count, -1, region);
        region.Blocks.Add(x);
        body.Blocks.Add(x);
        return x;
    }

    /// <summary>A body with no regions but its root (Shaped) copied into a new body of its own (a prototype's, from the held body): its root
    /// region, its variables, its blocks, nodes and arguments; the nodes numbered again in block order. The fields a copy keeps are the
    /// operation's (not NonNullThis, not a plan's Moves).</summary>
    static FBody Clone(FBody src)
    {
        var dst = new FBody(src.Method);
        // (a root region of its own: planning the copy adds blocks to its region)
        var root = dst.NewRegion(RegionKind.Root);
        root.Start = src.Root.Start; root.End = src.Root.End;
        dst.Root = root;
        dst.Regions.Add(root);
        for (int i = 0; i < src.VarCount; i++) { var v = src.Var(i); var w = dst.NewVar(v.Kind, v.Type); w.InFrame = v.InFrame; w.ArgIndex = v.ArgIndex; }
        var (blocks, args, _) = Copy(dst, src, root, ids: true);
        foreach (var y in blocks) root.Blocks.Add(y);
        root.Entry = blocks[0];
        foreach (var y in blocks) dst.Blocks.Add(y);
        foreach (var a in args) dst.Args.Add(a);
        return dst;
    }

    /// <summary>A prototype's blocks, nodes and arguments copied into the caller's body for a splice (the blocks in no list yet), and the
    /// map from each node to its copy. The copies are numbered as a body of their own (0 up, block order), as the splice then numbers
    /// those it keeps in the caller.</summary>
    static (List<FBlock> Blocks, List<FNode> Args, Dictionary<FNode, FNode> Map) CopyInto(FBody dst, FBody src)
    {
        var r = Copy(dst, src, default, ids: false);
        return r;
    }

    static (List<FBlock> Blocks, List<FNode> Args, Dictionary<FNode, FNode> Map) Copy(FBody dst, FBody src, FRegion region, bool ids)
    {
        var bmap = new FBlock[src.BlockCount];
        var blocks = new List<FBlock>(src.Blocks.Count);
        foreach (var x in src.Blocks) { var y = dst.NewBlock(x.Id, x.ILStart, region); bmap[x.Ix] = y; blocks.Add(y); }
        var nmap = new Dictionary<FNode, FNode>();
        int tmp = 0;
        foreach (var x in src.Blocks)
            foreach (var n in x.PhisThenCode())
            {
                var c = dst.NewNode(n.Op, n.Kind, n.SType, n.Type, n.X, n.ArgCount);
                c.I = n.I; c.D = n.D; c.Sub = n.Sub; c.Ovf = n.Ovf; c.Unsigned = n.Unsigned; c.Small = n.Small; c.Volatile = n.Volatile;
                c.Block = bmap[x.Ix]; c.Id = ids ? dst.NextId() : tmp++; c.ILOffset = n.ILOffset; c.Inl = n.Inl;
                nmap[n] = c;
            }
        foreach (var x in src.Blocks)
        {
            var y = bmap[x.Ix];
            foreach (var n in x.Phis) y.Phis.Add(nmap[n]);
            foreach (var n in x.Code) y.Code.Add(nmap[n]);
            foreach (var s in x.Succs) y.Succs.Add(bmap[s.Ix]);
            foreach (var s in x.Preds) y.Preds.Add(bmap[s.Ix]);
        }
        foreach (var (o, c) in nmap) { var a = c.A; foreach (var v in o.A) a.Add(nmap[v]); }
        var args = new List<FNode>(src.Args.Count);
        foreach (var a in src.Args) args.Add(nmap[a]);
        return (blocks, args, nmap);
    }
}
