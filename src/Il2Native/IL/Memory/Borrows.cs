#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Il2Native.IL.Ir;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Memory;

/// <summary>A body's borrow decisions: each counted value's ownership fact (Guaranteed with its path, or Owned
/// after a flip), and each speculative borrow's counter-evidence.</summary>
public sealed class BorrowFacts
{
    public readonly NodeTable<OwnFact> Own = new(OwnFact.Owned);
    public readonly NodeTable<BorrowEvidence> Evidence = new(BorrowEvidence.None);
    /// <summary>Speculative borrows that flipped to Owned (a Retain at the definition), for RcStats' flip categories.</summary>
    public readonly NodeTable<bool> Flipped = new(false);
}

/// <summary>Speculative borrows, path keys, the two proofs and flip decisions.
/// <para>Every counted reference load starts as a borrow of its source path: <c>LdFld</c> and <c>LdElem</c> (the old
/// front end's FieldBorrows, with its element and nested-field forms), <c>LdSFld</c> (FieldBorrows' static form and
/// StaticLoads' conditions), <c>VarLd</c> of a frame variable whose address is never taken, casts of a borrow
/// (forwarding), and loop phis whose inputs are one path or values read out of the phi itself (LocalBorrows:
/// <c>for (n = head; n != null; n = n.Next)</c>). Values that come through one another are one <b>group</b>: a phi, its
/// external input, and the self-derived chain that feeds it back; a group is decided as a whole, over the union of its
/// members' live ranges, with the union of their keys. A value read out of a group is a child group, decided after
/// its parent; if the parent flipped, the child is re-rooted at the parent's (now Owned) value.</para>
/// <para>A group stays Guaranteed when both proofs hold over its interval (Ownership.Liveness, exceptional edges
/// included, def excluded, last use included):</para>
/// <list type="number">
/// <item>Proof 1: no store in the body to a key that may alias a path key (type-based: fields by typical definition,
/// element keys by castable element types, a <c>ref T</c> slot by castable T, raw pointers are wild), except a store of
/// the group's own value (a self-store: lowering retains the new value before it releases the old one); no call whose
/// Mods ∪ ReleaseEffects, plus the static constructors it may start, hit a key; no release (explicit, or implied at a
/// last use or a store's old value) whose destroy effects hit a key; no static constructor started by the body's own
/// node; FilterMods when the group is live into a handler; the root alive (Arg: the caller's convention; Val: the
/// value live over the whole interval; Var: never written in it, never address-taken, never written by a filter;
/// Static: its key is a path key). Init-only keys (InitOnlyFields' rule) need no write check.</item>
/// <item>Proof 2: no other thread (the program reaches no Rt.SpawnCore), or every step key init-only.</item>
/// </list>
/// <para>Otherwise every member flips to Owned (one Retain at its definition). A path is at most three steps; anything
/// else is generic and Owned (Lobster's generic borrow is unsound). A Guaranteed value's interval includes every call
/// it is an argument of, so a Guaranteed argument never needs a KeepAlive.</para>
/// <para>Switches: IL2NATIVE_NO_SPEC_BORROWS (all), IL2NATIVE_NO_FIELD_BORROWS, IL2NATIVE_NO_ELEM_BORROWS,
/// IL2NATIVE_NO_STATIC_BORROWS, IL2NATIVE_NO_VAR_BORROWS, IL2NATIVE_NO_LOCAL_BORROWS (phi groups), IL2NATIVE_NO_INIT_ONLY,
/// IL2NATIVE_NO_SELF_STORES; the break twins IL2NATIVE_SPEC_BORROWS_BREAK (proof 1 ignores the body's own stores),
/// IL2NATIVE_INIT_ONLY_BREAK (every field init-only), IL2NATIVE_SELF_STORES_BREAK (every store a self-store).
/// IL2NATIVE_BORROW_STATS=1: counts per program on stderr at exit; IL2NATIVE_BORROW_TRACE=1: each flip.</para></summary>
public static class Borrows
{
    static bool Env(string n) => Environment.GetEnvironmentVariable(n) == "1";
    internal static readonly bool NoSpec = Env("IL2NATIVE_NO_SPEC_BORROWS");
    internal static readonly bool NoField = Env("IL2NATIVE_NO_FIELD_BORROWS");
    internal static readonly bool NoElem = Env("IL2NATIVE_NO_ELEM_BORROWS");
    internal static readonly bool NoStatic = Env("IL2NATIVE_NO_STATIC_BORROWS");
    internal static readonly bool NoVar = Env("IL2NATIVE_NO_VAR_BORROWS");
    internal static readonly bool NoThreadBorrows = Env("IL2NATIVE_NO_THREAD_BORROWS");
    /// <summary>IL2NATIVE_NO_TOKEN_BORROWS=1: proof 2 asks only the type-level KeyMayBeShared, not the containers' tokens
    /// (Analyzer.ContainersLocal).</summary>
    internal static readonly bool NoTokenBorrows = Env("IL2NATIVE_NO_TOKEN_BORROWS");
    /// <summary>IL2NATIVE_NO_STRUCT_FIELD_BORROWS=1: a reference read out of a field of a struct variable whose address is
    /// taken (a List's enumerator's _current) is counted, as before.</summary>
    internal static readonly bool NoStructField = Env("IL2NATIVE_NO_STRUCT_FIELD_BORROWS");
    /// <summary>IL2NATIVE_NO_ROOT_EXTEND=1: a borrow whose root value is not live over the borrow's whole interval is counted (as before); otherwise the plan keeps the root alive to the borrow's last use (Plan.Keep) and the borrow holds.</summary>
    internal static readonly bool NoRootExtend = Env("IL2NATIVE_NO_ROOT_EXTEND");
    internal static readonly bool NoLocal = Env("IL2NATIVE_NO_LOCAL_BORROWS");
    /// <summary>IL2NATIVE_LOCAL_BORROWS_BREAK=1 (SPEC 7 twin, the rule broken): a loop phi's group leaves out the keys of the
    /// steps that make it, so a store into them does not end the borrow (f1015 reads a freed node).</summary>
    internal static readonly bool BreakLocal = Env("IL2NATIVE_LOCAL_BORROWS_BREAK");
    internal static readonly bool NoInitOnly = Env("IL2NATIVE_NO_INIT_ONLY");
    internal static readonly bool NoCctorStatics = Env("IL2NATIVE_NO_CCTOR_STATICS");
    internal static readonly bool NoSelfStores = Env("IL2NATIVE_NO_SELF_STORES");
    /// <summary>IL2NATIVE_NO_PROVENANCE=1: a store through a reinterpreted ref names only its own shape's key, as before.</summary>
    internal static readonly bool NoProvenance = Env("IL2NATIVE_NO_PROVENANCE");
    /// <summary>IL2NATIVE_NO_STRICT_BORROWS=1: a reference read out of a field of a struct a ref argument names is counted, as before.</summary>
    internal static readonly bool NoStrictBorrows = Env("IL2NATIVE_NO_STRICT_BORROWS");
    /// <summary>IL2NATIVE_STRICT_BORROWS_BREAK=1 (SPEC 7 twin, the rule broken): a strict borrow lets calls run between its
    /// load and its last use (f1014 reads a freed object).</summary>
    internal static readonly bool BreakStrict = Env("IL2NATIVE_STRICT_BORROWS_BREAK");
    /// <summary>IL2NATIVE_NO_RAW_BLOCK_EFFECTS=1: a byte block move (SpanHelpers.Memmove, memset) is Wild again, whatever it writes over.</summary>
    internal static readonly bool NoRawBlock = Env("IL2NATIVE_NO_RAW_BLOCK_EFFECTS");
    internal static readonly bool NoReturnMods = Env("IL2NATIVE_NO_RETURN_MODS");
    /// <summary>IL2NATIVE_RETURN_MODS_BREAK=1 (SPEC 7 twin, the rule broken): a call's effects are only those on its normal
    /// return, also where a borrow is live into a handler of the call's exception (f1008 fails).</summary>
    internal static readonly bool BreakReturnMods = Env("IL2NATIVE_RETURN_MODS_BREAK");
    /// <summary>IL2NATIVE_NO_REF_LOCAL_BORROWS=1: a reference read through a field's or an element's address is generic (counted), as before.</summary>
    internal static readonly bool NoRefLocal = Env("IL2NATIVE_NO_REF_LOCAL_BORROWS");
    /// <summary>IL2NATIVE_NO_RESULT_PATHS=1: a getter's borrowed result with steps is counted at the call, as before.</summary>
    internal static readonly bool NoResultPaths = Env("IL2NATIVE_NO_RESULT_PATHS");
    /// <summary>IL2NATIVE_STRUCT_FIELD_BORROWS_BREAK / _REF_LOCAL_BORROWS_BREAK / _RESULT_PATHS_BREAK=1 (SPEC 7 twins, the rule
    /// broken): such a borrow names no key, so no store ends it (f72_foreach_borrow, f579_paths_for_generic fail).</summary>
    internal static readonly bool BreakStructField = Env("IL2NATIVE_STRUCT_FIELD_BORROWS_BREAK");
    internal static readonly bool BreakRefLocal = Env("IL2NATIVE_REF_LOCAL_BORROWS_BREAK");
    internal static readonly bool BreakResultPaths = Env("IL2NATIVE_RESULT_PATHS_BREAK");
    internal static readonly bool BreakSpec = Env("IL2NATIVE_SPEC_BORROWS_BREAK");
    internal static readonly bool BreakInitOnly = Env("IL2NATIVE_INIT_ONLY_BREAK");
    internal static readonly bool BreakSelfStores = Env("IL2NATIVE_SELF_STORES_BREAK");
    /// <summary>IL2NATIVE_FIELD_BORROWS_BREAK / _ELEM_ / _STATIC_ / _VAR_BORROWS_BREAK=1 (test switches, the rule broken): proof 1
    /// ignores the body's stores to a key of that kind (a field, an element, a static, a frame variable).</summary>
    internal static readonly bool BreakField = Env("IL2NATIVE_FIELD_BORROWS_BREAK");
    /// <summary>IL2NATIVE_CCTOR_STATICS_BREAK=1 (test switch, the rule broken): every static is taken as written only by its own type's
    /// static constructor (its key needs no write check).</summary>
    internal static readonly bool BreakCctorStatics = Env("IL2NATIVE_CCTOR_STATICS_BREAK");
    /// <summary>IL2NATIVE_ROOT_EXTEND_BREAK=1 (test switch, the rule broken): a use of a borrow does not keep its root value alive
    /// (Plan.KeepInto).</summary>
    internal static readonly bool BreakRootExtend = Env("IL2NATIVE_ROOT_EXTEND_BREAK");
    internal static readonly bool BreakElem = Env("IL2NATIVE_ELEM_BORROWS_BREAK");
    internal static readonly bool BreakStatic = Env("IL2NATIVE_STATIC_BORROWS_BREAK");
    internal static readonly bool BreakVar = Env("IL2NATIVE_VAR_BORROWS_BREAK");
    /// <summary>IL2NATIVE_NO_PATH_ALIAS=1: proof 1 decides by key types alone (the type-based test), paths of three steps; else, once
    /// OwnerFacts is solved, a store or call the type test flags breaks a borrow only if OwnerFacts.Conflicts agrees.
    /// IL2NATIVE_PATH_ALIAS_BREAK=1: the break twin, every store or call the alias test is asked about clears (the tests must fail).</summary>
    internal static readonly bool NoPathAlias = Env("IL2NATIVE_NO_PATH_ALIAS");
    internal static readonly bool BreakPathAlias = Env("IL2NATIVE_PATH_ALIAS_BREAK");
    /// <summary>IL2NATIVE_BORROW_STATS=1: the program's counts (loads, borrowed, flips by reason) on stderr at exit.</summary>
    public static readonly bool Stats = Env("IL2NATIVE_BORROW_STATS");
    internal static readonly bool Trace = Env("IL2NATIVE_BORROW_TRACE");

    /// <summary>The borrow facts of a body (see the class). <paramref name="liveness"/> is Ownership's liveness of
    /// this body (after its edge split); the body may already hold the naive plan's Retain and Release nodes (they are
    /// then the releases looked at) or none (the releases are those implied by last uses and stores). The body is not
    /// changed.</summary>
    public static BorrowFacts Analyze(PlanContext ctx, Ownership.Info liveness)
    {
        // (the counts are the last round's: each round has a solution of its own)
        if (Stats && !ReferenceEquals(Interlocked.Exchange(ref s_statsSolution, ctx.Solution), ctx.Solution)) Array.Clear(Counts);
        var a = new Analyzer(ctx, liveness, decide: true);
        a.Run();
        // (not kept per body: the body outlives the plan (a held body lives through lowering), and the analyzer holds the plan's
        // context and with it the body's ownership flow: every planned method's flow stayed live to the end of the self-compile's
        // lowering, most of what it ran out of memory with. IL2NATIVE_KEEP_BORROW_ANALYZERS=1: kept)
        if (s_keepAnalyzers) s_last.AddOrUpdate(ctx.Body, a);
        return a.Facts;
    }

    static readonly ConditionalWeakTable<Body, Analyzer> s_last = new();
    static readonly bool s_keepAnalyzers = Environment.GetEnvironmentVariable("IL2NATIVE_KEEP_BORROW_ANALYZERS") == "1";
    static ProgramSolution? s_statsSolution;

    /// <summary>A value's borrow path: the root and up to three field or element steps, or null (generic). For a
    /// loop phi's group it is the external input's path (the group's representative: its evidence holds the keys of
    /// the loop's steps too). From the last Analyze of the body, else computed from the body alone.</summary>
    public static BorrowPath? PathOf(PlanContext ctx, Node value)
    {
        if (!s_last.TryGetValue(ctx.Body, out var a))
        {
            a = new Analyzer(ctx, null, decide: false);
            a.Run();
            s_last.AddOrUpdate(ctx.Body, a);
        }
        return a.PathOf(value);
    }

    // ------------------------------------------------------------------ statistics

    /// <summary>IL2NATIVE_BORROW_SITES=file (with IL2NATIVE_BORROW_STATS=1): each counted load's decision, per function in
    /// node order (the last round's), written at exit.</summary>
    internal static readonly string? SitesFile = Stats && Environment.GetEnvironmentVariable("IL2NATIVE_BORROW_SITES") is { Length: > 0 } sf ? sf : null;
    static readonly List<string> s_sites = [];
    static ProgramSolution? s_sitesSolution;
    static int s_sitesHooked;
    internal static void AddSites(ProgramSolution sol, List<string> lines)
    {
        lock (s_sites)
        {
            if (!ReferenceEquals(s_sitesSolution, sol)) { s_sites.Clear(); s_sitesSolution = sol; }
            s_sites.AddRange(lines);
        }
        if (Interlocked.Exchange(ref s_sitesHooked, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (s_sites) System.IO.File.WriteAllLines(SitesFile!, s_sites); };
    }

    internal static readonly long[] Counts = new long[(int)Stat.Count];
    static int s_hooked;
    internal static void Count(Stat s, long n = 1)
    {
        if (!Stats) return;
        if (Interlocked.Exchange(ref s_hooked, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(Report());
        Interlocked.Add(ref Counts[(int)s], n);
    }

    /// <summary>The counts so far, one line per kind (IL2NATIVE_BORROW_STATS).</summary>
    public static string Report()
    {
        var c = Counts;
        long loads = c[(int)Stat.Loads], kept = c[(int)Stat.Borrowed];
        var sb = new System.Text.StringBuilder();
        sb.Append($"borrows: {loads} counted loads (field {c[(int)Stat.LoadField]}, elem {c[(int)Stat.LoadElem]}, static {c[(int)Stat.LoadStatic]}, var {c[(int)Stat.LoadVar]}), ");
        sb.Append($"{kept} borrowed ({(loads == 0 ? 0 : 100.0 * kept / loads):F1}%), {c[(int)Stat.Generic]} generic (no path or past 3 steps), {c[(int)Stat.Flipped]} flipped; ");
        sb.Append($"phis borrowed {c[(int)Stat.PhiBorrowed]}, casts {c[(int)Stat.CastBorrowed]}; init-only key uses {c[(int)Stat.InitOnlyUse]}; self-stores {c[(int)Stat.SelfStore]}; ref locals {c[(int)Stat.RefLocal]}, result paths {c[(int)Stat.ResultPath]}, path-alias saves {c[(int)Stat.PathAliasSaved]}; methods {c[(int)Stat.Methods]}\n");
        sb.Append("borrows: flips by first reason:");
        for (var s = Stat.FlipCallWild; s < Stat.Count; s++) if (c[(int)s] != 0) sb.Append(' ').Append(s.ToString()[4..]).Append('=').Append(c[(int)s]);
        return sb.ToString();
    }

    internal enum Stat
    {
        Methods, Loads, LoadField, LoadElem, LoadStatic, LoadVar, Borrowed, Generic, Flipped, PhiBorrowed, CastBorrowed, InitOnlyUse, SelfStore, RefLocal, ResultPath, PathAliasSaved,
        // flip reasons (first found)
        FlipCallWild, FlipCallKey, FlipIntrinsic, FlipStore, FlipWildStore, FlipVarWrite, FlipRelease, FlipCctor, FlipFilter, FlipRootDies, FlipThread, FlipParent,
        Count,
    }
}

/// <summary>What a value is for path purposes.</summary>
enum PK : byte { None, Trivial, Root, Member, Self }

sealed class PInfo
{
    public PK Kind;
    /// <summary>Root: the root path (no steps); Member: the group's path.</summary>
    public BorrowPath? Path;
    public Group? G;
    /// <summary>Self: the in-progress phi it was read out of, the keys of the steps from it, and the chain's nodes.</summary>
    public Node? Phi;
    public List<MemKey>? SelfKeys;
    public List<Node>? Chain;
    public static readonly PInfo None = new() { Kind = PK.None };
    public static readonly PInfo Trivial = new() { Kind = PK.Trivial };
}

/// <summary>Values decided together: one borrow, its forwards, a loop phi with its input and the chain that
/// feeds it back.</summary>
sealed class Group
{
    public Group? Merged;
    public Group Find() { var g = this; while (g.Merged != null) g = g.Merged; return g; }
    public readonly List<Node> Members = [];
    public BorrowPath Path = null!;
    /// <summary>Every key a write to which breaks the group (the path's steps, the static root, the loop's steps).</summary>
    public readonly List<MemKey> Keys = [];
    public readonly List<Group> Parents = [];
    /// <summary>The group's single origin load (LdFld/LdElem) and its base, for re-rooting when the parent flips.</summary>
    public Node? Origin;
    /// <summary>The origin's base object (the load's operand; for a load through an address, the address's object).</summary>
    public Node? OriginBase;
    /// <summary>How many of the path's last steps the origin reads (a getter's result: its whole borrowed path).</summary>
    public int OriginSteps = 1;
    public bool Rerootable = true;
    /// <summary>Val root: the node; Arg root: the Arg node.</summary>
    public Node? RootNode;
    public bool Loop;
    /// <summary>A reference read out of a field of a struct that a ref argument names (`this` of an enumerator's MoveNext): the slot may be written through
    /// aliases the keys do not see (the whole struct assigned, an array of them cleared), so the borrow holds only where nothing can write at all between its
    /// definition and its last use: no call, no store, no release. Keys empty; StrictKey is its last step's. Not in a threaded build.</summary>
    public bool Strict;
    public MemKey? StrictKey;
    /// <summary>A field of a struct variable in the frame (the group's keys are the variable's): a call that is given the
    /// variable's address, or a store through it, breaks the group; nothing else can write the field.</summary>
    public int FieldVar = -1;
    // decision
    public bool Decided, Holds;
    public Borrows.Stat Reason;
    public BorrowEvidence Evidence;
    public int Order;
}

sealed class Analyzer
{
    readonly PlanContext _ctx;

    /// <summary>Another thread may write a slot of the path (a key of a type it may reach, a static a worker touches).</summary>
    /// <remarks>(no path here is ever rooted Next: Plan.Kinds makes those after this analysis, from the values it left
    /// Owned, so every RootKind test in this file sees Val, Arg, Static or Var only)</remarks>
    bool PathMayBeShared(Group g, List<MemKey> keys)
    {
        var esc = _ctx.Solution.ThreadEscape;
        if (g.Path.Root == RootKind.Static && esc.KeyMayBeShared(_ctx.Solution.Keys[g.Path.Index])) return true;
        if (!Borrows.NoTokenBorrows && ContainersLocal(g, esc)) return false;
        foreach (var k in keys) if (k.Kind != KeyKind.Var && esc.KeyMayBeShared(k)) return true;
        return false;
    }

    /// <summary>Every slot the path reads is in an object only this thread reaches: each member is a load (a field or an element,
    /// or their address forms), and every container down its chain to the root has a token set that is not empty and whose
    /// tokens are all Local (IThreadFacts.TokensOf / OfToken, Memory/Threads.cs). A Local token's objects are reached by one thread
    /// for the whole run, so no other thread writes their slots, and each step key of the path is a slot of its container's
    /// objects. No: a container without a set (unknown, a node the token solve did not keep, an inlined copy), an empty set, a
    /// member that is no load (a phi, a merged group's value), a Sendable token (this first cut: no handoff op is checked
    /// against the borrow's interval), a group whose keys the chains do not show (Loop, Strict, a struct variable's field), a
    /// static root (KeyMayBeShared answers it), and shared canonical code (its node sets are not shown to cover every
    /// instantiation it runs for).</summary>
    bool ContainersLocal(Group g, IThreadFacts esc)
    {
        if (g.Loop || g.Strict || g.FieldVar >= 0 || g.Path.Root == RootKind.Static || g.Members.Count == 0) return false;
        var m = _body.Method;
        if (m.IsSharedByGenericInstantiations || m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        foreach (var member in g.Members)
        {
            var n = member;
            bool any = false;
            for (int depth = 0; n.Op is Opc.LdFld or Opc.LdElem or Opc.LdFldA or Opc.LdElemA && n.A.Length > 0; depth++)
            {
                if (depth > 16) return false;
                var c = n.A[0];
                if (c.Kind != VK.Ref || esc.TokensOf(m, c) is not { IsEmpty: false } ids) return false;
                foreach (int t in ids.Items) if (esc.OfToken(t) != ThreadClass.Local) return false;
                any = true;
                n = c;
            }
            if (!any) return false;
        }
        return true;
    }
    readonly Body _body;
    readonly Ownership.Info? _info;
    readonly bool _decide;
    readonly ProgramBorrows _pb;
    /// <summary>Ownership facts; <see cref="_paths"/>: proof 1 asks them to clear a type-based conflict.</summary>
    readonly OwnerFacts _owners;
    readonly bool _paths;
    BodyOwners? _bo;
    readonly Dictionary<Node, PInfo> _memo = new();
    readonly HashSet<Node> _inProgress = [];
    readonly List<Group> _groups = [];
    public readonly BorrowFacts Facts = new();
    readonly HashSet<int> _addressTakenVars = [], _filterWrittenVars = [];
    /// <summary>The Arg nodes of parameters the plan owns, by node id, with the parameter's index (Access).</summary>
    readonly Dictionary<int, int> _ownedArgs = [];
    readonly HashSet<MethodDesc> _intrinsics;
    string? _cause;
    OwnershipSignature? _sig;
    int _order;

    public Analyzer(PlanContext ctx, Ownership.Info? info, bool decide)
    {
        _ctx = ctx; _body = ctx.Body; _info = info; _decide = decide && info != null;
        _pb = ProgramBorrows.Of(ctx.Solution);
        _owners = OwnerFacts.Of(ctx.Solution);
        _paths = !Borrows.NoPathAlias && (!_owners.IsTop || Borrows.BreakPathAlias);
        _intrinsics = ctx.Summary is { } s ? [.. s.Intrinsics] : [];
    }

    public BorrowPath? PathOf(Node n)
    {
        var i = Info(n);
        return i.Kind switch { PK.Member => i.G!.Find().Path, PK.Root => i.Path, _ => null };
    }

    IEnumerable<Node> AllNodes() => _body.Blocks.SelectMany(b => b.Phis.Concat(b.Code));

    public void Run()
    {
        foreach (var n in AllNodes())
        {
            if (n.Op == Opc.LocA) _addressTakenVars.Add((int)n.I);
        }
        foreach (var r in _body.Regions)
            if (r.Kind == RegionKind.Filter)
                foreach (var b in Ownership.BlocksWithin(r)) foreach (var n in b.Code) if (n.Op == Opc.VarSt) _filterWrittenVars.Add((int)n.I);
        foreach (var n in AllNodes()) if (n.Kind == VK.Ref) Info(n);
        if (!_decide) return;
        Borrows.Count(Borrows.Stat.Methods);
        foreach (var n in AllNodes())
        {
            if (n.Op is Opc.LdNull or Opc.LdStr) Facts.Own[n] = OwnFact.Trivial;
            if (n.Kind != VK.Ref) continue;
            var st = n.Op switch { Opc.LdFld => Borrows.Stat.LoadField, Opc.LdElem => Borrows.Stat.LoadElem, Opc.LdSFld => Borrows.Stat.LoadStatic, Opc.VarLd => Borrows.Stat.LoadVar, _ => Borrows.Stat.Count };
            if (st == Borrows.Stat.Count) continue;
            Borrows.Count(Borrows.Stat.Loads); Borrows.Count(st);
            if (_memo.GetValueOrDefault(n)?.Kind != PK.Member) Borrows.Count(Borrows.Stat.Generic);
        }
        var groups = _groups.Select(g => g.Find()).Distinct().OrderBy(g => g.Order).ToList();
        foreach (var g in groups) Decide(g);
        foreach (var g in groups)
            foreach (var m in g.Members)
            {
                Facts.Evidence[m] = g.Evidence;
                bool load = m.Op is Opc.LdFld or Opc.LdElem or Opc.LdSFld or Opc.VarLd;
                if (g.Holds)
                {
                    Facts.Own[m] = OwnFact.Borrowed(g.Path);
                    if (load) Borrows.Count(Borrows.Stat.Borrowed);
                    else if (m.Op == Opc.Phi) Borrows.Count(Borrows.Stat.PhiBorrowed);
                    else Borrows.Count(Borrows.Stat.CastBorrowed);
                }
                else
                {
                    Facts.Own[m] = OwnFact.Owned;
                    Facts.Flipped[m] = true;
                    if (load) { Borrows.Count(Borrows.Stat.Flipped); Borrows.Count(g.Reason); }
                }
            }
        if (Borrows.SitesFile != null)
        {
            // (each counted load in block and node order, as lowering emits their retains, for tools/il-borrow-weight's
            // join with il-rcstats' executed counts)
            var fn = _ctx.Method.ToString()!;
            var lines = new List<string>();
            foreach (var b in _body.Blocks)
                foreach (var n in b.Code)
                {
                    if (n.Kind != VK.Ref) continue;
                    string? role = n.Op switch { Opc.LdFld => "field", Opc.LdElem => "element", Opc.LdSFld => "static", Opc.VarLd => _body.Vars[(int)n.I].InFrame ? "local-frame" : "local", _ => null };
                    if (role == null) continue;
                    string d = Facts.Own[n].Kind == OwnKind.Guaranteed ? "borrowed" : Facts.Flipped[n] ? "flip:" + groups.First(g => g.Members.Contains(n)).Reason.ToString()[4..] : "generic";
                    lines.Add(fn + "\t" + role + "\t" + d);
                }
            Borrows.AddSites(_ctx.Solution, lines);
        }
    }

    // ------------------------------------------------------------------ paths

    bool ParamOwned(int i)
    {
        if (_ctx.Entry.Kind == VariantKind.Owned && i < 32 && (_ctx.Entry.Mask & (1u << i)) != 0) return true;
        _sig ??= Signatures.Of(_ctx.Solution, _ctx.Method);
        return i < _sig.Params.Length && _sig.Params[i] == ParamConv.HandOver;
    }

    static bool IsCast(Node n) => n.Op is Opc.CastClass or Opc.IsInst
        || n.Op == Opc.Call && n.A.Length == 1 && n.A[0].Kind == VK.Ref && n.X is MethodDesc m && m.GetName() == "As"
           && m.OwningType is MetadataType ut && ut.GetName() == "Unsafe";

    PInfo RootOf(Node n) => new() { Kind = PK.Root, Path = new BorrowPath(RootKind.Val, n.Id) };

    PInfo Info(Node n)
    {
        if (_memo.TryGetValue(n, out var known)) return known;
        if (n.Op == Opc.Phi && _inProgress.Contains(n)) return new PInfo { Kind = PK.Self, Phi = n, SelfKeys = [], Chain = [] };
        var r = Compute(n);
        // (a loop phi reached through this node decided it already: it is in the phi's group, not a child of it)
        if (_memo.TryGetValue(n, out var set))
        {
            if (r.Kind == PK.Member && r.G!.Find() != set.G?.Find()) r.G.Find().Members.Remove(n);
            return set;
        }
        _memo[n] = r;
        return r;
    }

    Group NewGroup(Node member, BorrowPath path, IEnumerable<MemKey> keys, Group? parent)
    {
        var g = new Group { Path = path, Order = _order++ };
        g.Members.Add(member);
        g.Keys.AddRange(keys);
        if (parent != null) g.Parents.Add(parent);
        _groups.Add(g);
        return g;
    }

    PInfo Member(Group g) => new() { Kind = PK.Member, G = g };

    PInfo Compute(Node n)
    {
        if (n.Kind != VK.Ref) return PInfo.None;
        if (n.Op is Opc.LdNull or Opc.LdStr) return PInfo.Trivial;
        if (Borrows.NoSpec) return RootOf(n);
        switch (n.Op)
        {
            case Opc.Arg:
            {
                int i = (int)n.I;
                if (!ParamOwned(i)) return new PInfo { Kind = PK.Root, Path = new BorrowPath(RootKind.Arg, i) };
                _ownedArgs[n.Id] = i;
                return RootOf(n);
            }
            case Opc.LdSFld when n.X is FieldDesc sf:
            {
                if (Borrows.NoStatic || sf.IsThreadStatic) return RootOf(n);
                var key = MemKey.Static(sf);
                int id = _pb.Id(key);
                return Member(NewGroup(n, new BorrowPath(RootKind.Static, id), [key], null));
            }
            case Opc.VarLd:
            {
                int slot = (int)n.I;
                if (Borrows.NoVar || _addressTakenVars.Contains(slot) || _filterWrittenVars.Contains(slot)) return RootOf(n);
                return Member(NewGroup(n, new BorrowPath(RootKind.Var, slot), [MemKey.Var(slot)], null));
            }
            case Opc.LdFld when n.X is FieldDesc sf2 && !sf2.IsStatic && n.A.Length > 0 && n.A[0].Op == Opc.LocA && !Borrows.NoStructField && !Borrows.NoField && !Borrows.NoVar:
            {
                // (a field of a struct variable in the frame: the variable holds the count, and the borrow lasts until the
                // variable or the field is written; a call that takes the variable's address writes the field's key)
                int slot = (int)n.A[0].I;
                if (_filterWrittenVars.Contains(slot) || slot >= _body.Vars.Count || _body.Vars[slot].ArgIndex >= 0) return RootOf(n);
                if (!Borrows.BreakStructField && !IsolatedVar(slot)) return RootOf(n);
                var key = MemKey.Field(sf2);
                var path = new BorrowPath(RootKind.Var, slot, [new PathStep(_pb.Id(key), false)]);
                var fg = NewGroup(n, path, Borrows.BreakStructField ? [] : [MemKey.Var(slot)], null);
                if (!Borrows.BreakStructField) fg.FieldVar = slot;
                return Member(fg);
            }
            case Opc.LdFld when n.X is FieldDesc pf && !pf.IsStatic && n.A.Length > 0 && n.A[0] is { Op: Opc.Arg, Kind: VK.Ptr, Type: ByRefType { ParameterType.IsValueType: true } } pa
                && !Borrows.NoStrictBorrows && !Borrows.NoField && !_ctx.Threaded:
            {
                var pkey = MemKey.Field(pf);
                var ppath = new BorrowPath(RootKind.Arg, (int)pa.I, [new PathStep(_pb.Id(pkey), false)]);
                var sg = NewGroup(n, ppath, [], null);
                sg.Strict = true; sg.StrictKey = pkey; sg.Origin = n; sg.OriginBase = n.A[0];
                return Member(sg);
            }
            case Opc.LdFld when n.X is FieldDesc f && !f.IsStatic && n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                if (Borrows.NoField) return RootOf(n);
                return Step(n, n.A[0], MemKey.Field(f), false);
            case Opc.LdElem when n.A.Length > 0 && n.A[0].Kind == VK.Ref && n.A[0].Type is ArrayType { IsSzArray: true } at:
                if (Borrows.NoElem) return RootOf(n);
                return Step(n, n.A[0], MemKey.Elem(at.ElementType), true);
            // (a load through the address of a field or an element, a `ref` local: `ref Entry e = ref entries[i]; ... e.key`: the slot a
            // field or element load reads: ref-local forwarding. IL2NATIVE_NO_REF_LOCAL_BORROWS=1: generic, as before)
            case Opc.LdInd when !Borrows.NoRefLocal && n.A.Length == 1 && n.A[0] is { Op: Opc.LdFldA, X: FieldDesc { IsStatic: false } af } fa
                && fa.A.Length == 1 && fa.A[0].Kind == VK.Ref && !af.FieldType.IsValueType && !af.FieldType.IsPointer && !af.FieldType.IsByRef:
                if (Borrows.NoField) return RootOf(n);
                Borrows.Count(Borrows.Stat.RefLocal);
                return Steps(n, fa.A[0], [(MemKey.Field(af), false)], Borrows.BreakRefLocal);
            case Opc.LdInd when !Borrows.NoRefLocal && n.A.Length == 1 && n.A[0] is { Op: Opc.LdElemA } ea && ea.A.Length >= 1 && ea.A[0].Kind == VK.Ref
                && ea.A[0].Type is ArrayType { IsSzArray: true } eat && !eat.ElementType.IsValueType && !eat.ElementType.IsPointer:
                if (Borrows.NoElem) return RootOf(n);
                Borrows.Count(Borrows.Stat.RefLocal);
                return Steps(n, ea.A[0], [(MemKey.Elem(eat.ElementType), true)], Borrows.BreakRefLocal);
            case Opc.Phi:
                return Phi(n);
        }
        if (CallResult(n) is { } cr) return cr;
        if (IsCast(n))
        {
            var b = Info(n.A[0]);
            switch (b.Kind)
            {
                case PK.Member: { var g = b.G!.Find(); g.Members.Add(n); return Member(g); }
                case PK.Self: return new PInfo { Kind = PK.Self, Phi = b.Phi, SelfKeys = b.SelfKeys, Chain = [.. b.Chain!, n] };
                case PK.Trivial: return PInfo.Trivial;
            }
        }
        return RootOf(n);
    }

    readonly Dictionary<int, bool> _isolated = new();

    /// <summary>A struct variable whose address reaches code only as the base of a field access or as the this of a call of
    /// an instance method of its own type that returns no reference into it: no other code can write its fields.</summary>
    bool IsolatedVar(int slot)
    {
        if (_isolated.TryGetValue(slot, out var known)) return known;
        bool ok = _body.Vars[slot].Type is { IsValueType: true } vt && !vt.IsByRefLike;
        foreach (var node in AllNodes())
        {
            if (!ok) break;
            for (int i = 0; i < node.A.Length && ok; i++)
            {
                var a = node.A[i];
                if (a.Op != Opc.LocA || (int)a.I != slot) continue;
                ok = i == 0 && (node.Op is Opc.LdFld or Opc.StFld
                    || node.Op is Opc.Call && node.X is MethodDesc m && !m.Signature.IsStatic && m.OwningType == _body.Vars[slot].Type
                       && node.Kind is not (VK.Ptr or VK.Struct) && !(node.Type?.IsByRef ?? false));
            }
        }
        return _isolated[slot] = ok;
    }

    PInfo Step(Node n, Node baseNode, MemKey key, bool elem) => Steps(n, baseNode, [(key, elem)]);

    /// <summary>A value read out of <paramref name="baseNode"/> through one or more field or element steps: a load (one step), a load
    /// through a field's or an element's address, or a getter's borrowed result (its callee's path with the argument's path in front:
    /// ResultPath forwarding).</summary>
    PInfo Steps(Node n, Node baseNode, IReadOnlyList<(MemKey Key, bool Elem)> steps, bool keyless = false)
    {
        var b = Info(baseNode);
        BorrowPath? Extend(BorrowPath? p)
        {
            foreach (var (k, e) in steps) { if (p == null) return null; p = Next(p, new PathStep(_pb.Id(k), e)); }
            return p;
        }
        var keys = new List<MemKey>(steps.Count);
        foreach (var s in steps) keys.Add(s.Key);
        // (a single step is re-rooted at the base's Owned value when its parent flips; several are re-rooted with all of them)
        switch (b.Kind)
        {
            case PK.Self:
                return new PInfo { Kind = PK.Self, Phi = b.Phi, SelfKeys = [.. b.SelfKeys!, .. keys], Chain = [.. b.Chain!, n] };
            case PK.Member:
            {
                var pg = b.G!.Find();
                var p = Extend(pg.Path);
                if (p == null) return RootOf(n);
                if (pg.Strict)
                {
                    // (read out of a value that is itself held only for a pure stretch: so is this one)
                    var sg = NewGroup(n, p, [], pg);
                    sg.Strict = true; sg.StrictKey = keys[^1]; sg.Origin = n;
                    if (keys.Count == 1) sg.OriginBase = baseNode; else sg.Rerootable = false;
                    return Member(sg);
                }
                var gk = new List<MemKey>(pg.Keys.Count + keys.Count);
                gk.AddRange(pg.Keys); gk.AddRange(keys);
                var g = NewGroup(n, p, keyless ? [] : gk, pg);
                g.Origin = n; g.OriginBase = baseNode; g.OriginSteps = keys.Count;
                if (pg.Path.Root == RootKind.Val) g.RootNode = pg.RootNode;
                return Member(g);
            }
            case PK.Root:
            {
                var p = Extend(b.Path);
                if (p == null) return RootOf(n);
                var g = NewGroup(n, p, keyless ? [] : keys, null);
                g.Origin = n; g.OriginBase = baseNode; g.OriginSteps = keys.Count;
                g.RootNode = baseNode;
                return Member(g);
            }
        }
        return RootOf(n);
    }

    /// <summary>A direct call of a getter whose borrowed-return entry gives a path with steps from one of its parameters
    /// (Signatures' ReturnBorrow: <c>get_Current => _current</c>, <c>list[i]</c>): its result is read out of the argument through
    /// those steps, as a load chain would be (the plan keeps it borrowed only where it calls that entry, Plan.Call). A path from a
    /// whole parameter or a persistent static is the plan's own (Plan.Kinds). IL2NATIVE_NO_RESULT_PATHS=1: counted, as before.</summary>
    PInfo? CallResult(Node n)
    {
        if (Borrows.NoResultPaths || n.Op != Opc.Call || (CallKind)n.Sub != CallKind.Direct || n.X is not MethodDesc m || n.Kind != VK.Ref) return null;
        var sol = _ctx.Solution;
        if (!sol.Covers(m) || _intrinsics.Contains(m)) return null;
        if (Signatures.Demand(sol, m).ReturnBorrow is not { Root: RootKind.Arg, Steps.Length: > 0 } rb) return null;
        if (!Signatures.VariantsOf(sol, m).Contains(new Variant(VariantKind.BorrowReturn))) return null;
        int k = -1;
        for (int j = 0; j < n.A.Length; j++) if (Plan.ParamOf(n, j) == rb.Index) { k = j; break; }
        if (k < 0 || n.A[k].Kind != VK.Ref) return null;
        var steps = new List<(MemKey, bool)>(rb.Steps.Length);
        foreach (var s in rb.Steps)
        {
            var key = sol.Keys[s.Key];
            if (key.Kind is not (KeyKind.Field or KeyKind.Elem)) return null;
            steps.Add((key, s.Elem));
        }
        var r = Steps(n, n.A[k], steps, Borrows.BreakResultPaths);
        if (r.Kind == PK.Member) Borrows.Count(Borrows.Stat.ResultPath);
        return r;
    }

    /// <summary>How many steps a path may have: six where the path alias test decides proof 1 (the suffix test
    /// compares them), else three (the type-based test, whose precision falls with every step).</summary>
    int StepLimit => _paths ? 6 : 3;

    BorrowPath? Next(BorrowPath p, PathStep s) => p.Steps.Length >= StepLimit ? null : p.Then(s);

    /// <summary>LocalBorrows on SSA: a phi whose inputs are null, one path (the external input), or values read out of
    /// the phi itself through at most three steps.</summary>
    PInfo Phi(Node p)
    {
        if (Borrows.NoLocal) return RootOf(p);
        _inProgress.Add(p);
        var infos = p.A.Select(Info).ToList();
        _inProgress.Remove(p);
        Group? ext = null;
        BorrowPath? rootPath = null;
        Node? rootNode = null;
        var selfKeys = new List<MemKey>();
        var chain = new List<Node>();
        bool ok = true, anySelf = false;
        for (int i = 0; i < infos.Count && ok; i++)
        {
            var x = infos[i];
            switch (x.Kind)
            {
                case PK.Trivial: break;
                case PK.Self when x.Phi == p && x.SelfKeys!.Count <= StepLimit:
                    anySelf = true; selfKeys.AddRange(x.SelfKeys); chain.AddRange(x.Chain!);
                    break;
                case PK.Member:
                {
                    var g = x.G!.Find();
                    if (g.Strict) { ok = false; break; }
                    if (ext == null) ext = g;
                    else if (ext != g)
                    {
                        if (!BorrowPath.Same(ext.Path, g.Path)) { ok = false; break; }
                        Merge(ext, g);
                    }
                    break;
                }
                case PK.Root:
                    // (a parameter, or an Owned value: `for (var n = this; n != null; n = n.Next)`)
                    // (an Owned value made inside the loop, `head = new Node { Next = head }`, is not one value for the
                    // phi's whole range: the phi is Owned itself, and loops over it are rooted at it)
                    if (x.Path!.Root == RootKind.Val && Reaches(p.Block, p.A[i].Block)) { ok = false; break; }
                    if (rootPath == null) { rootPath = x.Path; rootNode = x.Path!.Root == RootKind.Val ? p.A[i] : null; }
                    else if (!BorrowPath.Same(rootPath, x.Path)) ok = false;
                    break;
                default: ok = false; break;
            }
        }
        if (ok && rootPath != null)
        {
            if (ext != null) ok = false;
            else { ext = NewGroup(p, rootPath, [], null); ext.RootNode = rootNode; ext.Members.Remove(p); }
        }
        // (a phi of one path with no loop: `x = c ? this.f : this.f` is rare; one of a path and self-derived values is
        // the loop. Both are groups; anything else is Owned)
        if (!ok || ext == null)
        {
            // (the chain was read out of the phi while it was unknown: forget it, it is read out of an Owned phi)
            foreach (var c in chain) _memo.Remove(c);
            return RootOf(p);
        }
        ext.Members.Add(p);
        ext.Loop |= anySelf;
        if (anySelf) ext.Rerootable = false;
        foreach (var k in selfKeys) if (!Borrows.BreakLocal && !ext.Keys.Contains(k)) ext.Keys.Add(k);
        var mi = Member(ext);
        foreach (var c in chain) { if (!ext.Members.Contains(c)) ext.Members.Add(c); _memo[c] = mi; }
        return mi;
    }

    /// <summary>Block <paramref name="to"/> is reachable from <paramref name="from"/> (itself included).</summary>
    static bool Reaches(Block from, Block to)
    {
        var seen = new HashSet<Block>();
        var work = new Stack<Block>();
        work.Push(from);
        while (work.Count > 0)
        {
            var b = work.Pop();
            if (b == to) return true;
            if (seen.Add(b)) foreach (var s in b.Succs) work.Push(s);
        }
        return false;
    }

    void Merge(Group into, Group from)
    {
        if (into == from) return;
        from.Merged = into;
        foreach (var m in from.Members) if (!into.Members.Contains(m)) into.Members.Add(m);
        foreach (var k in from.Keys) if (!into.Keys.Contains(k)) into.Keys.Add(k);
        foreach (var pa in from.Parents) if (!into.Parents.Contains(pa)) into.Parents.Add(pa);
        into.Rerootable = false;
        into.Order = Math.Max(into.Order, from.Order);
    }

    // ------------------------------------------------------------------ decisions

    void Fail(Group g, Borrows.Stat why, BorrowEvidence ev)
    {
        g.Holds = false; g.Reason = why; g.Evidence = ev;
        if (Borrows.Trace) Console.Error.WriteLine($"borrow flip {_ctx.Method} {string.Join(",", g.Members.Select(m => m + ":" + m.Op))} path {g.Path}: {why.ToString()[4..]}{(_cause != null ? " at " + _cause : "")}");
        _cause = null;
    }

    /// <summary>The group reads a list out of a field (a list slot, init-only by the rule above): its root is not kept alive past its own
    /// last use for the sake of the borrow, as other roots are (root extend): the list, held by a local after its owner is let go, is a
    /// counted reference, as it was, and the owner goes when .NET's goes (a weak reference to it, or a finalizer, would tell).</summary>
    bool ListSlotPath(Group g) => g.Keys.Any(k => k.Kind == KeyKind.Field && k.Target is FieldDesc kf && ProgramBorrows.IsListField(kf));

    void Decide(Group g)
    {
        g.Decided = true;
        // the parents first (they are made before their children: lower order)
        foreach (var pa in g.Parents.Select(x => x.Find()))
        {
            if (!pa.Decided) Decide(pa);
            if (pa.Holds) continue;
            // the parent flipped: the child is read out of its Owned value (one origin), or flips too
            if (g.Rerootable && g.Parents.Count == 1 && g.OriginBase != null && g.Path.Steps.Length >= g.OriginSteps && (g.Strict || g.Keys.Count >= g.OriginSteps))
            {
                int ns = g.Strict ? 1 : g.OriginSteps;
                var last = g.Path.Steps[^ns..];
                List<MemKey> rkeys = g.Strict ? [g.StrictKey!.Value] : g.Keys.GetRange(g.Keys.Count - ns, ns);
                g.Strict = false;
                g.Path = new BorrowPath(RootKind.Val, g.OriginBase.Id, last);
                g.Keys.Clear(); g.Keys.AddRange(rkeys);
                g.RootNode = g.OriginBase;
                g.Parents.Clear();
                break;
            }
            Fail(g, Borrows.Stat.FlipParent, new BorrowEvidence(KeySet.Empty, true, false));
            return;
        }
        var live = _info!;
        // the interval: per block, the hull of the members' live ranges
        var interval = new Dictionary<Block, (int From, int To)>();
        foreach (var m in g.Members)
            foreach (var (b, r) in LiveRange(m, live))
                interval[b] = interval.TryGetValue(b, out var o) ? (Math.Min(o.From, r.From), Math.Max(o.To, r.To)) : r;
        var keys = g.Keys.Where(k => !_pb.InitOnly(k) && !CctorOnlyStatic(k)).ToList();
        int initOnly = g.Keys.Count - keys.Count;
        if (initOnly > 0) Borrows.Count(Borrows.Stat.InitOnlyUse);
        // proof 2: no other thread
        // (a path over memory no other thread can write is as safe as without threads: the keys' containers are
        // unshared by the thread escape analysis, Memory/Threads.cs. IL2NATIVE_NO_THREAD_BORROWS=1: every path through
        // memory fails in a threaded build, as before)
        if (_ctx.Threaded && (Borrows.NoThreadBorrows ? g.Path.Root == RootKind.Static || keys.Any(k => k.Kind != KeyKind.Var) : PathMayBeShared(g, keys)))
        { Fail(g, Borrows.Stat.FlipThread, new BorrowEvidence(KeySet.Empty, false, true)); return; }
        // the root alive
        if (g.Path.Root == RootKind.Val)
        {
            var rootNode = g.RootNode;
            if (rootNode == null || (Borrows.NoRootExtend || ListSlotPath(g) || g.Loop || rootNode.Block.Region.Kind != RegionKind.Root || g.Members.Any(m => m.Op == Opc.Phi || m.Block.Region != rootNode.Block.Region)) && !Covers(LiveRange(rootNode, live), interval)) { Fail(g, Borrows.Stat.FlipRootDies, new BorrowEvidence(KeySet.Empty, true, false)); return; }
        }
        var members = g.Members.ToHashSet();
        var alias = _pb.Aliases(keys);
        int varSlot = g.Path.Root == RootKind.Var ? g.Path.Index : -1;
        bool planned = _body.Blocks.Any(b => b.Code.Any(n => n.Op is Opc.Release or Opc.Retain));
        // FilterMods: a filter (here or in any frame up the stack) runs before a handler that uses the group
        if (keys.Count > 0 && _body.Regions.Any(r => r.IsHandler && interval.TryGetValue(r.Entry, out var hr) && hr.From == 0 && live.LiveIn[r.Entry].Overlaps(members)))
        {
            var fm = _pb.FilterMods();
            if (alias.Hits(fm)) { Fail(g, Borrows.Stat.FlipFilter, new BorrowEvidence(fm, false, false)); return; }
        }
        if (g.Strict)
        {
            // (nothing may run between the load and the last use: a call, a store, a release, a block operation breaks it)
            foreach (var b in _body.Blocks)
            {
                if (!interval.TryGetValue(b, out var sr) || sr.To < sr.From) continue;
                for (int i = Math.Max(sr.From, 0); i <= sr.To && i < b.Code.Count; i++)
                {
                    var sn = b.Code[i];
                    if (Borrows.BreakStrict && sn.Op is Opc.Call or Opc.NewObj or Opc.CallI) continue;
                    if (sn.Op is Opc.Call or Opc.NewObj or Opc.CallI or Opc.StFld or Opc.StSFld or Opc.StElem or Opc.StInd or Opc.InitObj or Opc.CpBlk or Opc.InitBlk or Opc.Intrinsic or Opc.VarSt or Opc.Release or Opc.Retain or Opc.Throw or Opc.Rethrow or Opc.LocAlloc or Opc.InitArray)
                    { Fail(g, Borrows.Stat.FlipStore, new BorrowEvidence(KeySet.All, false, false)); return; }
                }
            }
            g.Holds = true; g.Evidence = BorrowEvidence.None;
            return;
        }
        if (keys.Count == 0 && varSlot < 0) { g.Holds = true; return; }
        foreach (var b in _body.Blocks)
        {
            if (!interval.TryGetValue(b, out var r) || r.To < r.From) continue;
            Dictionary<Node, int>? lastUse = planned ? null : LastUses(b, live);
            // (the block's entry releases what a predecessor holds that is dead here)
            if (!planned && r.From == 0)
                foreach (var pr in b.Preds)
                    foreach (var v in live.LiveOut[pr])
                        if (!live.LiveIn[b].Contains(v) && !members.Contains(v) && Counted(v) && ReleaseOf(g, alias, v)) return;
            for (int i = Math.Max(r.From, 0); i <= r.To && i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (Effect(g, n, members, alias, varSlot)) return;
                if (!planned)
                {
                    // the releases this node implies: its counted operands' last uses that do not move, an unused result
                    for (int k = 0; k < n.A.Length; k++)
                    {
                        var a = n.A[k];
                        if (!Counted(a) || members.Contains(a) || lastUse!.GetValueOrDefault(a, -1) != i || Ownership.Consumes(n, k)) continue;
                        if (Array.IndexOf(n.A, a) != k) continue;
                        if (ReleaseOf(g, alias, a)) return;
                    }
                    if (Counted(n) && !members.Contains(n) && !live.LiveOut[b].Contains(n) && !lastUse!.ContainsKey(n) && !n.IsTerminator && ReleaseOf(g, alias, n)) return;
                }
            }
        }
        g.Holds = true;
        g.Evidence = BorrowEvidence.None;
    }

    // (a type object is immortal too: its release frees nothing)
    static bool Counted(Node v) => v.Op is not (Opc.LdNull or Opc.LdStr or Opc.TypeOf) && (v.Kind == VK.Ref || v.Kind == VK.Struct && v.Type != null && Kinds.Counted(v.Type));

    /// <summary>A release of a value: of its exact types when the type sets know them (ProgramSolution.ExactTypes),
    /// else of its static type.</summary>
    bool ReleaseOf(Group g, AliasSet alias, Node v)
    {
        if (_ctx.Solution.ExactTypes(_ctx.Method, v) is { } ts)
        {
            foreach (var t in ts) if (Release(g, alias, t)) return true;
            return false;
        }
        return Release(g, alias, v.Type);
    }

    /// <summary>For the trace: the keys of a call's effects that hit the path's alias set.</summary>
    string HitKeys(KeySet e, AliasSet alias)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var k in e.Keys.Items)
            if (alias.Ids.Contains(k)) sb.Append(sb.Length > 0 ? ", " : "").Append(_ctx.Solution.Keys[k]);
        return sb.ToString();
    }

    bool Release(Group g, AliasSet alias, TypeDesc? t)
    {
        var e = _pb.DestroyEffects(t);
        if (!alias.Hits(e)) return false;
        if (Borrows.Trace) _cause ??= "a release of " + t + " (destroy effects " + (e.Wild ? "*" : string.Join(",", e.Keys.Items.ToArray().Select(k => _ctx.Solution.Keys[k].ToString()))) + ")";
        Fail(g, Borrows.Stat.FlipRelease, new BorrowEvidence(e, false, false));
        return true;
    }

    /// <summary>The node's own effect on the group's keys; true when it breaks the group (and the group failed).</summary>
    bool Effect(Group g, Node n, HashSet<Node> members, AliasSet alias, int varSlot)
    {
        MemKey? stored = null; Node? value = null; bool wild = false; TypeDesc? oldType = null; List<MemKey>? extra = null, typed = null; Node? container = null;
        if (g.FieldVar >= 0 && (n.Op is Opc.Call or Opc.NewObj or Opc.CallI or Opc.StFld) && n.A.Any(a => a.Op == Opc.LocA && (int)a.I == g.FieldVar))
        {
            Fail(g, Borrows.Stat.FlipVarWrite, new BorrowEvidence(KeySet.Empty, false, false));
            return true;
        }
        switch (n.Op)
        {
            case Opc.StFld when n.X is FieldDesc f:
                stored = f.IsStatic ? MemKey.Static(f) : MemKey.Field(f); value = n.A.ElementAtOrDefault(1); oldType = f.FieldType;
                if (!f.IsStatic && n.A.Length > 0 && n.A[0].Kind == VK.Ref) container = n.A[0];
                if (n.A.Length > 0 && n.A[0].Kind != VK.Ref) extra = MethodSummary.Provenance(n.A[0]).ToList();
                break;
            case Opc.StSFld when n.X is FieldDesc sf: stored = MemKey.Static(sf); value = n.A.ElementAtOrDefault(0); oldType = sf.FieldType; break;
            case Opc.StElem:
                stored = n.A[0].Type is ArrayType sat ? MemKey.Elem(sat.ElementType) : MemKey.Slot(n.A[2].Type ?? _body.Method.Context.GetWellKnownType(WellKnownType.Object));
                value = n.A[2]; oldType = n.A[2].Type;
                if (n.A[0].Type is ArrayType { IsSzArray: true } && n.A[0].Kind == VK.Ref) container = n.A[0];
                break;
            case Opc.StInd: case Opc.InitObj:
            {
                var addr = n.A[0];
                var t = MethodSummary.StoredType(n);
                extra = MethodSummary.Provenance(addr).ToList();
                value = n.Op == Opc.StInd ? n.A.ElementAtOrDefault(1) : null; oldType = t;
                switch (addr.Op)
                {
                    case Opc.LdFldA when addr.X is FieldDesc af:
                        stored = af.IsStatic ? MemKey.Static(af) : MemKey.Field(af);
                        if (!af.IsStatic && addr.A.Length == 1 && addr.A[0].Kind == VK.Ref) container = addr.A[0];
                        break;
                    case Opc.LdSFldA when addr.X is FieldDesc asf: stored = MemKey.Static(asf); break;
                    case Opc.LdElemA when addr.A.Length > 0 && addr.A[0].Type is ArrayType aat:
                        stored = MemKey.Elem(aat.ElementType);
                        if (aat.IsSzArray && addr.A[0].Kind == VK.Ref) container = addr.A[0];
                        break;
                    case Opc.LocA: stored = MemKey.Var((int)addr.I); break;
                    // (a raw pointer into the body's stackalloc buffer (no key) or into an array's elements: MethodSummary.RawTargetOf)
                    case var _ when addr.Kind == VK.Ptr && MethodSummary.RawTargetOf(addr) is { Proven: true } rt:
                        if (rt.Place == MethodSummary.RawPlace.Elements) stored = MemKey.Elem(rt.Element!);
                        break;
                    default:
                        if (addr.Type is ByRefType br) stored = MemKey.Slot(br.ParameterType);
                        else if (t != null && addr.Kind == VK.Ptr && addr.Type is not PointerType && addr.Type?.IsPointer != true && addr.Op is Opc.Arg) stored = MemKey.Slot(t);
                        else wild = true;
                        break;
                }
                break;
            }
            case Opc.VarSt: stored = MemKey.Var((int)n.I); value = n.A.ElementAtOrDefault(0); oldType = _body.Vars[(int)n.I].Type; break;
            case Opc.CpBlk: case Opc.InitBlk:
                if (n.A.Length > 0 && MethodSummary.RawTargetOf(n.A[0]) is { Proven: true } bt) { if (bt.Place == MethodSummary.RawPlace.Elements) stored = MemKey.Elem(bt.Element!); }
                else if (n.A.Length > 0 && MethodSummary.TypedBlockKeys(n.A[0], _body.Method) is { } tk) typed = tk;
                else wild = true;
                break;
            case Opc.Call when members.Contains(n) && IsCast(n): break; // (Unsafe.As of the group's own value: a forward)
            case Opc.Call: case Opc.NewObj: case Opc.CallI:
            {
                // (an argument whose count the call takes, at its last use: the callee may free it, and a callee's
                // release effects leave out its parameters, Solver.ReleasedTypes: it is this call's release)
                for (int mk = 0; mk < n.A.Length; mk++)
                    if ((n.Moves & (1u << mk)) != 0 && Counted(n.A[mk]) && !members.Contains(n.A[mk]) && ReleaseOf(g, alias, n.A[mk])) return true;
                var (e, intrinsic) = CallEffect(n, members);
                if (alias.Hits(e) && CallClears(g, n, alias, intrinsic)) { Borrows.Count(Borrows.Stat.PathAliasSaved); e = KeySet.Empty; }
                if (alias.Hits(e)) { if (Borrows.Trace) _cause = n.Op + " " + (n.X as MethodDesc)?.ToString() + (e.Wild && !intrinsic && ProgramBorrows.WildWhyOn && n.X is MethodDesc wm ? " [wild: " + _pb.WildWhyCall(n, _body.Method, wm) + "]" : "") + (!e.Wild && ProgramBorrows.WildWhyOn ? " [keys: " + HitKeys(e, alias) + "]" : ""); Fail(g, e.Wild ? (intrinsic ? Borrows.Stat.FlipIntrinsic : Borrows.Stat.FlipCallWild) : Borrows.Stat.FlipCallKey, new BorrowEvidence(e, false, false)); return true; }
                break;
            }
            case Opc.Release when n.A.Length > 0 && !members.Contains(n.A[0]) && Counted(n.A[0]):
                if (ReleaseOf(g, alias, n.A[0])) return true;
                break;
        }
        // a static constructor this node may start
        var cc = _pb.CctorEffects(_body.Method, n);
        if (!cc.IsEmpty && alias.Hits(cc)) { Fail(g, Borrows.Stat.FlipCctor, new BorrowEvidence(cc, false, false)); return true; }
        if (Borrows.BreakSpec) return false;
        if (wild && (alias.Any || varSlot >= 0)) { Fail(g, Borrows.Stat.FlipWildStore, new BorrowEvidence(KeySet.All, false, false)); return true; }
        // (a store through a ref a reinterpreting call made writes the location of the original ref too: Summary.Provenance)
        // (a block write through a typed raw pointer: MethodSummary.TypedBlockKeys)
        if (typed != null)
            foreach (var tk in typed)
                if (alias.Hits(tk)) { Fail(g, Borrows.Stat.FlipStore, new BorrowEvidence(new KeySet(_ctx.Solution.Pool.Of(_pb.Id(tk)), false), false, false)); return true; }
        if (extra != null && !Borrows.NoProvenance)
            foreach (var ek in extra)
                if (ek.Kind != KeyKind.Var && alias.Hits(ek)) { Fail(g, Borrows.Stat.FlipStore, new BorrowEvidence(new KeySet(_ctx.Solution.Pool.Of(_pb.Id(ek)), false), false, false)); return true; }
        if (stored is not { } k) return false;
        bool self = !Borrows.NoSelfStores && (Borrows.BreakSelfStores || value != null && members.Contains(value) && StoresOwnSlot(n, value, members));
        bool hit = k.Kind == KeyKind.Var ? k.Index == varSlot : alias.Hits(k);
        // (another object's slot of the same key: the suffix test of the container's path against the borrow's)
        if (hit && !self && k.Kind != KeyKind.Var && container != null && StoreClears(g, container, k)) { hit = false; Borrows.Count(Borrows.Stat.PathAliasSaved); }
        if (hit && k.Kind switch { KeyKind.Field => Borrows.BreakField, KeyKind.Elem => Borrows.BreakElem, KeyKind.Static => Borrows.BreakStatic, KeyKind.Var => Borrows.BreakVar, _ => false }) return false;
        if (hit)
        {
            if (self) Borrows.Count(Borrows.Stat.SelfStore);
            else
            {
                var ws = k.Kind == KeyKind.Var ? KeySet.Empty : new KeySet(_ctx.Solution.Pool.Of(_pb.Id(k)), false);
                Fail(g, k.Kind == KeyKind.Var ? Borrows.Stat.FlipVarWrite : Borrows.Stat.FlipStore, new BorrowEvidence(ws, false, false));
                return true;
            }
        }
        // the old value's release (a counted slot)
        if (oldType != null && Kinds.Counted(oldType) && Release(g, alias, oldType)) return true;
        return false;
    }

    /// <summary>A self-store stores the borrowed value itself: a member that is a load, or a cast of one. Then no value of the
    /// group is displaced that was not already put back: the store of a load of the slot's key into a slot of that key replaces an old value
    /// with the one the borrow holds, whichever object's slot it is (the same slot: nothing changes; another: the borrowed value's own slot is
    /// untouched and its count stays). That holds only when the load is the group's one reader of the key. Another member that reads it, or a
    /// phi that may carry a read (`for (n = h; n != null;) { next = n.Next; n.Next = prev; ... }`: `prev` is a phi of `n`, the walk's
    /// `next` and `n` are reads of Next), may be the very old value the store displaces and releases: its count was that slot's, so the
    /// borrow is gone. Not a self-store, a write to the path.</summary>
    static bool StoresOwnSlot(Node st, Node value, HashSet<Node> members)
    {
        while (IsCast(value) && value.A.Length > 0) value = value.A[0];
        if (value.Op is not (Opc.LdFld or Opc.LdSFld or Opc.LdElem)) return false;
        if (st.Op is not (Opc.StFld or Opc.StSFld or Opc.StElem)) return false;
        foreach (var x in members)
        {
            if (x == value) continue;
            if (IsCast(x) && x.A.Length > 0 && x.A[0] == value) continue;
            if (x.Op == Opc.Phi) return false;
            if (x.Op == value.Op && (x.Op == Opc.LdElem || x.X == value.X)) return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ the path alias test

    /// <summary>The path as OwnerFacts takes it. A parameter the plan owns is a value root of the borrows (RootOf: it holds its own
    /// count), but to the alias test it is still a parameter: the caller may pass that one object for another parameter too
    /// (`Getter(c, c)`, f579), and OwnerFacts relates a value root to a parameter by provenance alone, which says nothing of the
    /// caller's arguments. So its root is the parameter (Arg), as every other parameter's is (RootsMayAlias: two parameters may
    /// alias).</summary>
    AccessPath Access(BorrowPath p) =>
        p.Root == RootKind.Val && p.Index >= 0 && _ownedArgs.TryGetValue(p.Index, out int arg) ? new(PathRoot.Arg, arg, p.Steps) : AccessOf(p);

    static AccessPath AccessOf(BorrowPath p) => new(p.Root switch
    {
        RootKind.Arg => PathRoot.Arg, RootKind.Val => PathRoot.Val, RootKind.Static => PathRoot.Static, _ => PathRoot.Var,
    }, p.Index, p.Steps);

    /// <summary>Proof 1 may ask OwnerFacts about this group: its path names every slot its keys stand for. Not a loop's group (its
    /// members sit one or more loop steps below the path), not a field of a frame struct (its own rule), not a strict one.</summary>
    bool AskPaths(Group g) => _paths && !g.Loop && g.FieldVar < 0 && !g.Strict;

    /// <summary>Where an object operand of a store or call is, as an access path of this body: the path of a group that is decided and
    /// holds (it holds over the operand's whole live range, so at this use too), a parameter, else the value itself as a root (OwnerFacts
    /// relates value roots by their provenance). Null for an operand that is not an object reference (the callee's root becomes Any).</summary>
    AccessPath? Where(Node v)
    {
        if (v.Kind != VK.Ref) return null;
        var i = Info(v);
        if (i.Kind == PK.Member && i.G!.Find() is { Decided: true, Holds: true, Strict: false, Loop: false } vg) return Access(vg.Path);
        if (i.Kind == PK.Root && i.Path != null) return Access(i.Path);
        return new AccessPath(PathRoot.Val, v.Id, []);
    }

    bool StoreClears(Group g, Node container, MemKey k)
    {
        if (!AskPaths(g)) return false;
        if (Borrows.BreakPathAlias) return true;
        if (Where(container) is not { } c) return false;
        _bo ??= _owners.Body(_ctx);
        return !_owners.Conflicts(new SlotRef(c, _pb.Id(k)), Access(g.Path), _bo, out _);
    }

    /// <summary>A call the type test flags breaks the group only if one of its targets' Writes, with the call's operands put in for
    /// the targets' parameters, conflicts with the path, or their release effects hit its keys (finalizers: writes with root Any).
    /// Writes are closed over the callees and the static constructors they may start, as Mods is. An intrinsic,
    /// an indirect call, a target outside the solution: the type test's answer.</summary>
    bool CallClears(Group g, Node n, AliasSet alias, bool intrinsic)
    {
        if (!AskPaths(g) || intrinsic || n.Op == Opc.CallI || n.X is not MethodDesc) return false;
        if (Borrows.BreakPathAlias) return true;
        var typed = n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct ? _ctx.Solution.CallTargetsOf(_ctx.Method, n.Id) : null;
        var targets = typed ?? _ctx.Solution.CallTargets(n);
        if (targets.Count == 0) return false;
        _bo ??= _owners.Body(_ctx);
        var path = Access(g.Path);
        AccessPath? ArgPath(int p)
        {
            if (n.Op == Opc.NewObj && p == 0) return new AccessPath(PathRoot.Val, n.Id, []);
            for (int k = 0; k < n.A.Length; k++) if (Plan.ParamOf(n, k) == p) return Where(n.A[k]);
            return null;
        }
        foreach (var t in targets)
        {
            if (!_ctx.Solution.Covers(t)) return false;
            if (alias.Hits(_ctx.Solution.Facts(t).ReleaseEffects)) return false;
            var mo = _owners.Method(t);
            foreach (var w in mo.Writes)
            {
                if (w.Wild) return false;
                if (_owners.Conflicts(new SlotRef(w.Container.Substitute(ArgPath), w.Key), path, _bo, out _)) return false;
            }
        }
        return true;
    }

    /// <summary>A call's effects on a group: the callees' whole Mods when the group is live into a handler the call's
    /// exception can reach (the callee may write on its way out, and the handler uses the borrow), else only what the
    /// callees may write on the runs that return (ProgramSolution.ReturnMods: a throw helper's work is then none of
    /// the group's business, since the group is dead if it throws). IL2NATIVE_NO_RETURN_MODS=1: always the whole Mods.</summary>
    (KeySet Effects, bool Intrinsic) CallEffect(Node n, HashSet<Node> members)
    {
        if (n.Op == Opc.CallI || n.X is not MethodDesc m) return (KeySet.All, false);
        if (n.Op == Opc.Call && _intrinsics.Contains(m))
        {
            // (Interlocked.Exchange(ref this._f, v) and the like: the key of the address, as Summary records it)
            if (IntrinsicSignatures.WritesThroughFirstRef(m) && n.A.Length > 0 && MethodSummary.AddressKey(n.A[0]) is { } ak)
                return (new KeySet(_ctx.Solution.Pool.Of(_pb.Id(ak)), false), true);
            // (a block move of memory that holds no reference: what its ref names, and no reference)
            if (!Borrows.NoProvenance && !Borrows.NoRawBlock && IntrinsicSignatures.IsRawBlockWrite(m) && n.A.Length > 0 && MethodSummary.WritesNoReferences(n.A[0]))
                return (new KeySet(_ctx.Solution.Pool.Of(MethodSummary.WrittenKeys(n.A[0]).Select(pk => _pb.Id(pk)).Distinct().ToList()), false), true);
            // (a block copy or fill into the body's stackalloc buffer (nothing) or an array's elements: MethodSummary.RawTargetOf)
            if ((IntrinsicSignatures.IsBlockWrite(m) || IntrinsicSignatures.IsRawBlockWrite(m)) && n.A.Length > 0 && MethodSummary.RawTargetOf(n.A[0]) is { Proven: true } bt)
                return (bt.Place == MethodSummary.RawPlace.Elements ? new KeySet(_ctx.Solution.Pool.Of(_pb.Id(MemKey.Elem(bt.Element!))), false) : KeySet.Empty, true);
            // (through a typed raw pointer: MethodSummary.TypedBlockKeys)
            if ((IntrinsicSignatures.IsBlockWrite(m) || IntrinsicSignatures.IsRawBlockWrite(m)) && n.A.Length > 0 && MethodSummary.TypedBlockKeys(n.A[0], _ctx.Method) is { } tk)
                return (new KeySet(_ctx.Solution.Pool.Of(tk.Select(k => _pb.Id(k)).Distinct().ToList()), false), true);
            return (ProgramSolution.IntrinsicEffects(_ctx.Solution, _ctx.Method, m), true);
        }
        bool full = Borrows.NoReturnMods || !Borrows.BreakReturnMods && Ownership.ExceptionSuccs(n.Block).Any(h => _info!.LiveIn.TryGetValue(h, out var li) && li.Overlaps(members));
        return (_pb.CallEffects(n, full, _ctx.Method), false);
    }

    /// <summary>Per block, where the value is live: from after its definition (or the block's start) to its last use
    /// (or the block's end when live out); exceptional and phi successors are in the liveness already.</summary>
    Dictionary<Block, (int From, int To)> LiveRange(Node v, Ownership.Info live)
    {
        var r = new Dictionary<Block, (int, int)>();
        foreach (var b in _body.Blocks)
        {
            int from;
            if (v.Block == b && !b.Phis.Contains(v))
            {
                int at = b.Code.IndexOf(v);
                if (at < 0) continue;
                from = at + 1;
            }
            else if (v.Block == b || live.LiveIn.TryGetValue(b, out var li) && li.Contains(v)) from = 0;
            else continue;
            int to;
            if (live.LiveOut.TryGetValue(b, out var lo) && lo.Contains(v)) to = b.Code.Count - 1;
            else
            {
                to = from - 1;
                for (int i = from; i < b.Code.Count; i++) if (Uses(b.Code[i], v, live)) to = i;
            }
            r[b] = (from, to);
        }
        return r;
    }

    static bool Uses(Node n, Node v, Ownership.Info live)
    {
        foreach (var a in n.A)
            if (a == v || live.Bases.TryGetValue(a, out var bs) && bs.Contains(v)) return true;
        return false;
    }

    /// <summary>The root's live range covers the interval at every point.</summary>
    static bool Covers(Dictionary<Block, (int From, int To)> root, Dictionary<Block, (int From, int To)> interval)
    {
        foreach (var (b, r) in interval)
        {
            if (r.To < r.From) continue;
            if (!root.TryGetValue(b, out var x) || x.From > r.From || x.To < r.To) return false;
        }
        return true;
    }

    /// <summary>The last use, in the block, of each counted value not live out of it.</summary>
    static Dictionary<Node, int> LastUses(Block b, Ownership.Info live)
    {
        var d = new Dictionary<Node, int>();
        var lo = live.LiveOut[b];
        for (int i = 0; i < b.Code.Count; i++)
            foreach (var a in b.Code[i].A)
            {
                if (lo.Contains(a)) continue;
                if (Counted(a)) d[a] = i;
                if (live.Bases.TryGetValue(a, out var bs)) foreach (var x in bs) if (!lo.Contains(x)) d[x] = i;
            }
        return d;
    }

    /// <summary>A static only its own type's static constructor stores (ProgramSolution.WrittenOnlyByOwnCctor), read
    /// anywhere but in that constructor: no call or store of this body can write it, so its key needs no write check
    /// (the object it holds keeps the static's count). IL2NATIVE_NO_CCTOR_STATICS=1: off.</summary>
    bool CctorOnlyStatic(MemKey k)
    {
        if (k.Kind != KeyKind.Static || Borrows.NoCctorStatics || k.Target is not FieldDesc f) return false;
        if (Borrows.BreakCctorStatics) return true;
        if (_ctx.Method.IsStaticConstructor && _ctx.Method.OwningType.GetTypeDefinition() == f.OwningType.GetTypeDefinition()) return false;
        return _ctx.Solution.WrittenOnlyByOwnCctor(f);
    }
}

/// <summary>A group's write-breaking keys, expanded by type-based aliasing to dense key ids (keys interned after the
/// solve are in no method's Mods).</summary>
sealed class AliasSet(IdSet ids, bool any, Func<MemKey, bool> contains)
{
    public readonly IdSet Ids = ids;
    /// <summary>There is a key at all (a wild write hits).</summary>
    public readonly bool Any = any;
    public bool Hits(KeySet s) => Any && (s.Wild || s.Keys.Overlaps(Ids));
    public bool Hits(MemKey k) => Any && contains(k);
}

/// <summary>The program-wide facts the borrows read, per solution, made when first asked for: key aliasing, init-only
/// keys, destroy effects per type, the static constructors a call may start, FilterMods.</summary>
sealed class ProgramBorrows
{
    static readonly bool s_noEmptyTargets = Environment.GetEnvironmentVariable("IL2NATIVE_NO_EMPTY_TARGETS") == "1";
    static readonly ConditionalWeakTable<ProgramSolution, ProgramBorrows> s_of = new();
    public static ProgramBorrows Of(ProgramSolution s) { lock (s_of) return s_of.GetValue(s, x => new ProgramBorrows(x)); }

    readonly ProgramSolution _s;
    ProgramBorrows(ProgramSolution s) { _s = s; }

    public int Id(MemKey k) => _s.Keys.Intern(k);

    // ---- aliasing (RefStores' rule: a ref T names any slot of type T; Unsafe.As merges)

    List<(int Id, MemKey Key)>? _slots;
    bool? _aliased;
    bool AnyUnsafeAs => _aliased ??= _s.Methods.Items.Any(m => _s.Summary(m) is { } su && su.Aliased.Count > 0);

    static TypeDesc? TypeOfKey(MemKey k) => k.Kind switch
    {
        KeyKind.Field or KeyKind.Static => ((FieldDesc)k.Target!).FieldType,
        KeyKind.Elem or KeyKind.Slot => (TypeDesc)k.Target!,
        _ => null,
    };

    bool MayAlias(TypeDesc a, TypeDesc b, bool byRef = false)
    {
        if (a == b) return true;
        // (__UniversalCanon stands for any type, reference or value)
        if (a == a.Context.UniversalCanonType || b == b.Context.UniversalCanonType) return true;
        if (a.IsValueType || b.IsValueType || a.IsPointer || b.IsPointer || a.IsByRef || b.IsByRef) return false;
        if (byRef && s_refInvarianceBreak) return false;
        if (byRef && !s_noRefInvariance) return SameLocationType(a, b) || SameLocationType(b, a) || RefCastTarget(a) || RefCastTarget(b);
        if (AnyUnsafeAs) return true;
        if (a.IsInterface || b.IsInterface || a.IsObject || b.IsObject || a.IsGenericParameter || b.IsGenericParameter) return true;
        // (a field key's type is its typical definition's: List<T>._items is a T[], which may be any array of references)
        if (OpenType(a) || OpenType(b)) return true;
        return a.CanCastTo(b) || b.CanCastTo(a);
    }

    /// <summary>IL2NATIVE_NO_REF_INVARIANCE=1: a write through an address (a slot key) may write any location of a type
    /// castable to or from its own, as any other key. By default byrefs are invariant (ECMA-335 III.1.8.1.2.2: a ref T
    /// points at a location declared T): a slot of a reference type aliases only a field or static of that type (or of an
    /// open type that may be it), unless Unsafe.As reinterprets something as it (RefCastTarget). Array elements keep the
    /// castability test: covariance and GetArrayDataReference give a ref T into an array of another element type. So Dictionary's _entries (an Entry[]) is not written by the array
    /// pool's ref Array writes (word_count's FindValue keeper). IL2NATIVE_REF_INVARIANCE_BREAK=1, the break twin (f999):
    /// a slot aliases nothing of another type, Unsafe.As ignored.</summary>
    static readonly bool s_noRefInvariance = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REF_INVARIANCE") == "1";
    static readonly bool s_refInvarianceBreak = Environment.GetEnvironmentVariable("IL2NATIVE_REF_INVARIANCE_BREAK") == "1";

    /// <summary>A location declared <paramref name="decl"/> (open: the typical definition's type, any instantiation of it)
    /// may be one declared <paramref name="t"/>.</summary>
    static bool SameLocationType(TypeDesc decl, TypeDesc t)
    {
        if (decl == t) return true;
        if (decl.IsGenericParameter || decl.IsSignatureVariable || decl.Context.IsCanonicalDefinitionType(decl, CanonicalFormKind.Any)) return true;
        if (decl is ArrayType da) return t is ArrayType ta && da.IsSzArray == ta.IsSzArray && da.Rank == ta.Rank && SameLocationType(da.ElementType, ta.ElementType);
        if (decl is ByRefType or PointerType) return t.GetType() == decl.GetType() && SameLocationType(((ParameterizedType)decl).ParameterType, ((ParameterizedType)t).ParameterType);
        if (decl.HasInstantiation && OpenType(decl))
        {
            if (!t.HasInstantiation || t.GetTypeDefinition() != decl.GetTypeDefinition()) return false;
            for (int i = 0; i < decl.Instantiation.Length; i++) if (!SameLocationType(decl.Instantiation[i], t.Instantiation[i])) return false;
            return true;
        }
        return false;
    }

    HashSet<TypeDesc>? _refCastTargets;
    bool _refCastAny;
    /// <summary>A ref of type t may point at a location of another type: t is one of some summary's RefViews (Unsafe.As
    /// and its kin), or one of them is open and may be t (a shared generic's).</summary>
    bool RefCastTarget(TypeDesc t)
    {
        if (_refCastTargets == null)
        {
            var set = new HashSet<TypeDesc>();
            bool any = false;
            void Add(TypeDesc x)
            {
                if (x.IsGenericParameter || x.IsSignatureVariable || OpenType(x)) any = true;
                else set.Add(x);
            }
            foreach (var m in _s.Methods.Items)
                if (_s.Summary(m) is { } su) foreach (var v in su.RefViews) Add(v);
            _refCastAny = any;
            Thread.MemoryBarrier();
            _refCastTargets = set;
        }
        return _refCastAny || _refCastTargets.Contains(t);
    }

    static bool OpenType(TypeDesc t) => t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || t.IsCanonicalSubtype(CanonicalFormKind.Any);

    /// <summary>The ids of every key a write to which may write one of these (the keys themselves; slot keys and, for
    /// an element key, element keys of a castable type).</summary>
    public AliasSet Aliases(List<MemKey> keys)
    {
        if (keys.Count == 0) return new AliasSet(IdSet.Empty, false, _ => false);
        if (_slots == null)
        {
            if (_s.Methods.Count > 0) _s.Facts(_s.Methods[0]); // (the Mods solved: their keys interned)
            _slots = [];
            for (int i = 0; i < _s.Keys.Count; i++) if (_s.Keys[i].Kind is KeyKind.Slot or KeyKind.Elem) _slots.Add((i, _s.Keys[i]));
        }
        var ids = new List<int>();
        var set = new HashSet<MemKey>();
        foreach (var k in keys)
        {
            if (k.Kind == KeyKind.Var) continue;
            ids.Add(Id(k)); set.Add(k);
            var t = TypeOfKey(k);
            if (t == null) continue;
            foreach (var (id, sk) in _slots)
            {
                if (sk == k) continue;
                if (sk.Kind == KeyKind.Elem && k.Kind != KeyKind.Elem) continue;
                if (MayAlias((TypeDesc)sk.Target!, t, sk.Kind == KeyKind.Slot && k.Kind is KeyKind.Field or KeyKind.Static)) { ids.Add(id); set.Add(sk); }
            }
        }
        bool any = keys.Any(k => k.Kind != KeyKind.Var);
        return new AliasSet(_s.Pool.Of(ids), any, mk => set.Contains(mk) || mk.Kind is KeyKind.Slot or KeyKind.Elem && keys.Any(k => k.Kind != KeyKind.Var && TypeOfKey(k) is { } kt
            && !(mk.Kind == KeyKind.Elem && k.Kind != KeyKind.Elem) && MayAlias((TypeDesc)mk.Target!, kt, mk.Kind == KeyKind.Slot && k.Kind is KeyKind.Field or KeyKind.Static)));
    }

    // ---- init-only keys (InitOnlyFields.InitOnlyKey on the IR)

    readonly Dictionary<FieldDesc, bool> _initOnly = new();
    bool? _initOnlyOff;

    public bool InitOnly(MemKey k)
    {
        if (k.Kind != KeyKind.Field) return false;
        if (Borrows.BreakInitOnly) return true;
        if (Borrows.NoInitOnly) return false;
        var f = (FieldDesc)k.Target!;
        if (_initOnly.TryGetValue(f, out var r)) return r;
        return _initOnly[f] = ComputeInitOnly(f);
    }

    /// <summary>The field is `initonly`, of a class; no code takes its address (the constant propagation's field
    /// addresses: without it, IL2NATIVE_NO_SCCP, nothing is init-only), reflection cannot set it (no FieldInfo.SetValue
    /// reached), and every store to it is in a constructor of its own type, at most one per constructor, on `this`, in
    /// no loop, in a constructor that does not chain to another of its type that stores it too.</summary>
    bool ComputeInitOnly(FieldDesc f)
    {
        // (a field of a list, `Children = new()`: not declared initonly, but stored by nothing except the constructors of its own
        // type, once each on `this` (the checks below), it never changes once the object is made, as an initonly field never does: a
        // part list's slot is such a field. IL2NATIVE_NO_INIT_ONLY_LISTS=1: initonly fields only, as before)
        if (!(f.IsInitOnly || IsListField(f)) || f.IsStatic || f.OwningType.IsValueType || f.IsThreadStatic) return false;
        _initOnlyOff ??= Reach.ProgramFacts.Off || _s.Methods.Items.Any(m => m.GetName().StartsWith("SetValue", StringComparison.Ordinal) && DerivesFrom(m.OwningType, "System.Reflection", "FieldInfo"));
        if (_initOnlyOff == true) return false;
        if (s_initOnlyListsBreak && IsListField(f)) return true;
        var own = f.OwningType.GetTypeDefinition();
        var key = MemKey.Field(f);
        var writers = new List<MethodDesc>();
        // (the stores of every key indexed once: ProgramSolution.StoreIdx)
        if (_s.AddressTaken(key)) return false;
        {
            foreach (var (m, n) in _s.StoresOfKey(key))
            {
                if (n > 1 || !m.IsConstructor || m.OwningType.GetTypeDefinition() != own) return false;
                writers.Add(m);
            }
        }
        foreach (var w in writers) if (!OnceOnThis(w, key, writers)) return false;
        return true;
    }


    static readonly bool s_noInitOnlyLists = Environment.GetEnvironmentVariable("IL2NATIVE_NO_INIT_ONLY_LISTS") == "1";
    /// <summary>IL2NATIVE_INIT_ONLY_LISTS_BREAK=1 (SPEC 7 twin, the rule broken): every List field is init-only, whoever stores
    /// it (f1016 reads a freed list).</summary>
    static readonly bool s_initOnlyListsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_INIT_ONLY_LISTS_BREAK") == "1";
    internal static bool IsListField(FieldDesc f) => !s_noInitOnlyLists && f.FieldType is MetadataType { IsInterface: false } lt && lt.GetName() == "List`1" && lt.GetNamespace() == "System.Collections.Generic";

    static bool DerivesFrom(TypeDesc? t, string ns, string name)
    {
        for (; t != null; t = t.BaseType) if (t is MetadataType mt && mt.GetName() == name && mt.GetNamespace() == ns) return true;
        return false;
    }

    /// <summary>The constructor's one store of the key is on `this`, in no loop, and it chains to no constructor of its
    /// type that stores it (the constructor imported again: import is deterministic).</summary>
    bool OnceOnThis(MethodDesc ctor, MemKey key, List<MethodDesc> writers)
    {
        Body body;
        try
        {
            if (ctor.GetTypicalMethodDefinition() is not EcmaMethod typical) return false;
            MethodIL il = EcmaMethodIL.Create(typical);
            if (ctor != typical) il = new InstantiatedMethodIL(ctor, il);
            body = Importer.Import(ctor, il);
        }
        catch (Exception) { return false; }
        var looping = Looping(body);
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.StFld && n.X is FieldDesc f && MemKey.Field(f) == key && (n.A[0].Op != Opc.Arg || n.A[0].I != 0 || looping.Contains(b))) return false;
                if (n.Op == Opc.Call && n.X is MethodDesc c && c != ctor && writers.Contains(c)) return false;
            }
        return true;
    }

    /// <summary>The blocks on a cycle of the CFG.</summary>
    static HashSet<Block> Looping(Body body)
    {
        var r = new HashSet<Block>();
        foreach (var b in body.Blocks)
        {
            var seen = new HashSet<Block>();
            var work = new Stack<Block>(b.Succs);
            while (work.Count > 0)
            {
                var x = work.Pop();
                if (x == b) { r.Add(b); break; }
                if (seen.Add(x)) foreach (var s in x.Succs) work.Push(s);
            }
        }
        return r;
    }

    // ---- destroy effects: the solve's, per type (ProgramSolution.DestroyEffects)

    readonly Dictionary<TypeDesc, KeySet> _destroy = new();

    /// <summary>A release of a value of static type t: the Mods of the finalizers and weak-mark hooks its destroy can
    /// run (freeing writes no live object's field).</summary>
    public KeySet DestroyEffects(TypeDesc? t)
    {
        if (t == null) return _s.DestroyEffects(null);
        if (_destroy.TryGetValue(t, out var r)) return r;
        return _destroy[t] = _s.DestroyEffects(t);
    }

    // ---- calls: Mods ∪ ReleaseEffects of every target

    readonly Dictionary<MethodDesc, KeySet> _calls = new(), _returns = new();

    /// <summary>Mods ∪ ReleaseEffects of every target (<paramref name="full"/>), or only what they may write on the runs
    /// that return: their ReturnMods ∪ ReleaseEffects, and nothing for a target that never returns.</summary>
    public KeySet CallEffects(Node call, bool full = true, MethodDesc? caller = null)
    {
        // (a clear of arrays whose elements hold no count: their elements only, ProgramSolution.ElementsClearedAt)
        if (!full && caller != null && (CallKind)call.Sub == CallKind.Direct && _s.ElementsClearedAt(caller, call) is { } cleared) return cleared;
        // (a virtual call's targets over its receiver's type set, when the type sets know it)
        var typed = caller != null && call.Op == Opc.Call && (CallKind)call.Sub != CallKind.Direct ? _s.CallTargetsOf(caller, call.Id) : null;
        var targets = typed ?? _s.CallTargets(call);
        // (no target: over the type sets, a receiver that can only be null, `_comparer` of a HashSet<long> made with
        // the default comparer: the call can only throw, it writes nothing. IL2NATIVE_NO_EMPTY_TARGETS=1: Wild. Else a
        // call the solve cannot see through)
        if (targets.Count == 0) return typed != null && !s_noEmptyTargets && call.X is MethodDesc { OwningType.IsDelegate: false } ? KeySet.Empty : KeySet.All;
        var e = KeySet.Empty;
        foreach (var t in targets)
        {
            e = e.Join(full ? Of(t) : OfReturn(t), _s.Pool);
            if (e.Wild) break;
        }
        return e;
    }

    internal static readonly bool WildWhyOn = Environment.GetEnvironmentVariable("IL2NATIVE_BORROW_WILD_WHY") == "1";

    /// <summary>WildWhy of a call: of each target it may reach that is wild (a virtual call's, over the type sets).</summary>
    internal string WildWhyCall(Node call, MethodDesc caller, MethodDesc m)
    {
        var typed = call.Op == Opc.Call && (CallKind)call.Sub != CallKind.Direct ? _s.CallTargetsOf(caller, call.Id) : null;
        var targets = typed ?? _s.CallTargets(call);
        if (targets.Count == 0) return WildWhy(m);
        var r = new List<string>();
        foreach (var t in targets) if (WildWhy(t) is var w && w != "not wild") r.Add(w);
        return r.Count == 0 ? "no target wild" : string.Join(" | ", r);
    }

    /// <summary>IL2NATIVE_BORROW_WILD_WHY=1: why a callee's effects are wild, the first chain of callees to a method that is wild
    /// by itself (a diagnostic: these are the calls no alias test can see through).</summary>
    internal string WildWhy(MethodDesc t)
    {
        var seen = new HashSet<MethodDesc>();
        var chain = new List<string>();
        string? Walk(MethodDesc m, int depth)
        {
            if (!seen.Add(m) || depth > 12) return null;
            if (!_s.Covers(m)) return ProgramSolution.DeclaredImport(_s, m) != null ? null : m + " (outside the solution)";
            if (!_s.Facts(m).Mods.Wild) return null;
            var su = _s.Summary(m)!;
            if (su.WildStores) return m + " (a store through an unknown address)";
            if (su.CallsUnknown) return m + " (a call it cannot see: calli, a delegate, an unresolved target)";
            foreach (var im in su.Intrinsics)
                if (!su.IntrinsicsByAddress.Contains(im) && ProgramSolution.IntrinsicEffects(_s, m, im).Wild) return m + " (the intrinsic " + im + ")";
            var cs = new List<MethodDesc>(su.Calls);
            foreach (var sc in su.SlotCalls) cs.AddRange((sc.NodeId >= 0 ? _s.CallTargetsOf(m, sc.NodeId) : null) ?? _s.Targets(sc.Slot));
            foreach (var x in su.Initializes) if (x.GetStaticConstructor() is { } cctor) cs.Add(cctor);
            foreach (var c in cs) if (Walk(c, depth + 1) is { } r) return m + " -> " + r;
            return m + " (wild through a cycle)";
        }
        return Walk(t, 0) ?? "not wild";
    }

    KeySet Of(MethodDesc t)
    {
        if (_calls.TryGetValue(t, out var r)) return r;
        if (!_s.Covers(t)) r = ProgramSolution.DeclaredImport(_s, t) ?? KeySet.All;   // (a declared host import: its keys, Solver.Callee)
        else
        {
            var f = _s.Facts(t);
            // (the solve's Mods include the static constructors it may start)
            r = f.Mods.Join(f.ReleaseEffects, _s.Pool);
        }
        _calls[t] = r;
        return r;
    }

    KeySet OfReturn(MethodDesc t)
    {
        if (_returns.TryGetValue(t, out var r)) return r;
        if (!_s.Covers(t)) r = ProgramSolution.DeclaredImport(_s, t) ?? KeySet.All;
        else if (_s.Summary(t) is { MayReturn: false } && ProgramSolution.DeclaredEffects(_s, t) == null) r = KeySet.Empty;
        else r = _s.ReturnMods(t);
        _returns[t] = r;
        return r;
    }

    /// <summary>What a node of the method may start itself (Summary's Initializes rules): a static of another type, a
    /// static method, constructor or value type method of a type that is not beforefieldinit, a constructor.</summary>
    public KeySet CctorEffects(MethodDesc method, Node n)
    {
        TypeDesc? t = null;
        switch (n.Op)
        {
            case Opc.LdSFld or Opc.LdSFldA or Opc.StSFld when n.X is FieldDesc sf:
                if (sf.OwningType != method.OwningType) t = sf.OwningType;
                break;
            case Opc.Call when (CallKind)n.Sub == CallKind.Direct && n.X is MethodDesc m:
                if (!m.IsStaticConstructor && (m.Signature.IsStatic || m.IsConstructor || m.OwningType.IsValueType) && m.OwningType is MetadataType { IsBeforeFieldInit: false } it) t = it;
                break;
            case Opc.NewObj when n.X is MethodDesc ctor:
                if (ctor.OwningType is MetadataType { IsBeforeFieldInit: false } ct && !ct.IsString) t = ct;
                break;
        }
        if (t?.GetStaticConstructor() is not { } cctor) return KeySet.Empty;
        return Of(cctor);
    }

    // ---- FilterMods

    KeySet? _filterMods;

    /// <summary>The effects of every reachable method with a filter (the filter's code is the method's): it may run
    /// during the first pass, before a handler of any frame below it.</summary>
    public KeySet FilterMods()
    {
        if (_filterMods is { } known) return known;
        var r = KeySet.Empty;
        // (a FirstChanceException handler runs at the throw, Rt.OnThrow, before any handler of any frame: the filters' timing. backlog 162817, t804)
        bool throwJoined = MethodSummary.NoThrowEdges || !Ir.Constants.FirstChance;
        foreach (var m in _s.Methods.Items)
        {
            if (!throwJoined) { throwJoined = true; if (MethodSummary.ThrowEdgesOf(m.Context).OnThrow is { } onThrow) r = r.Join(Of(onThrow), _s.Pool); }
            if (r.Wild) break;
            if (m.GetTypicalMethodDefinition() is not EcmaMethod em) continue;
            bool filter;
            try { filter = EcmaMethodIL.Create(em) is { } il && il.GetExceptionRegions().Any(x => x.Kind == ILExceptionRegionKind.Filter); }
            catch (Exception) { filter = false; }
            if (filter) r = r.Join(Of(m), _s.Pool);
        }
        _filterMods = r;
        return r;
    }
}
