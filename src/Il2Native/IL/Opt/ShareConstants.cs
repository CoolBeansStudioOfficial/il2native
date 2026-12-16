#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Functions whose bodies differ only in some i32 constants (the type ids, static addresses and table indices of a
/// generic method's instantiations over reference types) and in which member of such a group they call: one body for
/// the group, the differing constants its last parameters; the members become stubs that pass theirs. Traces stay
/// exact: a group of one frame name keeps it on the shared body (the stubs are hidden, and direct calls go to the
/// shared body); a group whose names differ (a second pass, over what the first left) keeps each member as its frame,
/// a stub every call goes through, and the shared body lends its place (lines, inlined calls) to the stub's frame
/// (il2native.frames lists such bodies; host/engine.mjs). Positions in the library's files are not compared: a trace
/// shows no lines there. Two members' bodies are the same graph, so their nodes correspond by their places (arguments,
/// then each block's phis and code in order). IL2NATIVE_SHARE_STATS=1 prints what is shared, IL2NATIVE_SHARE_WHY=1 the
/// families still apart and why.
/// </summary>
public static class ShareConstants
{
    public static readonly bool StatsOn = Environment.GetEnvironmentVariable("IL2NATIVE_SHARE_STATS") == "1";
    public static readonly bool WhyOn = Environment.GetEnvironmentVariable("IL2NATIVE_SHARE_WHY") == "1";
    const int MaxSlots = 6;
    /// <summary>A generic family's hidden parameters (its dictionary, as .NET's shared code has one): more than other
    /// groups may have (128: a generic method of the program over a dozen collections, p3's Use&lt;T&gt;, takes 39,
    /// f687's 88; the hidden parameters cost only at the calls, which Pays counts).</summary>
    const int MaxFamilySlots = 128;
    /// <summary>A family's body shorter than this (nodes), a member of which is called from inside a loop, is not shared
    /// where its members call different functions: the call through the table is then made every turn, and the engine's
    /// optimizing tier inlines neither the body into the loop nor the callee into the body (a dictionary's TryGetValue
    /// over its FindValue: 2.2 ns a lookup, tools/kernels/colstr-parts.cs), for a body's length saved a member. One called
    /// from no loop stays shared (a list's Grow over its Capacity's setter: direct, the engine inlines the setter up the
    /// chain into whatever adds; tools/kernels/tree-parts.cs, the build 4% slower otherwise).</summary>
    const int IndirectMin = 32;

    /// <summary>A constant's value: its number and its symbol (an address, a type id, a function's table slot).</summary>
    readonly record struct Val(long I, object? X)
    {
        public bool Same(Val o) => I == o.I && LowCompare.SameSymbol(X, o.X);
    }

    /// <summary>A body's nodes by their places: the arguments, then each block's phis and code.</summary>
    /// <summary>(Made once per body: a run's last steps change in place only the bodies of the callers they rewrite, whose orders go
    /// then (Run); the others they change are new bodies (the stubs, the shared bodies' copies). The first run's orders kept for the
    /// second (lend), let go after it.)</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<FBody, List<FNode>> s_order = new();
    static List<FNode> Order(LowFunction f)
    {
        var b = f.Body!;
        if (s_order.TryGetValue(b, out var l)) return l;
        l = new List<FNode>(b.Args);
        foreach (var x in b.Blocks) { l.AddRange(x.Phis); l.AddRange(x.Code); }
        return s_order.GetOrAdd(b, l);
    }

    static bool IsLoad(FNode n) => n.Op == Opc.Lo && n.L is >= LOp.I32Load and <= LOp.I64Load32U;

    // ------------------------------------------------------------------ groups

    /// <summary>The groups (partition refinement: a function's key masks its i32 constants and names each call by the
    /// callee's group, until the groups stop splitting).</summary>
    static List<List<LowFunction>> Groups(LowModule m, HashSet<LowFunction> mayThrow, bool lend, BodyKey.Symbols symbols)
    {
        // (a stub an earlier run made is no candidate: its calls went to the shared body, and a group of stubs would only
        // be stubs of stubs)
        var live = new List<LowFunction>(m.Functions.Count);
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null && !f.IsImport && !f.Dead && !IsStub(f)) live.Add(f);
        var cls = new Dictionary<LowFunction, int>(live.Count);
        foreach (var f in live) cls[f] = 0;
        // (each body walked once, on every core: the hash of its key with every call of a member written as the mark alone,
        // and the members it calls in the key's order; a round's hash is that hash with the callees' groups added, so the
        // rounds read no body. Equal keys give equal hashes, as before; the members of a group are compared key by key below)
        var fixedHash = new (ulong, ulong)[live.Count];
        var callees = new LowFunction[live.Count][];
        var zero = cls;
        // (a body's hash without its frame's name, and its callees, kept on its census (ShareMemo) for the run after and made again only
        // when the body, its frame flag or its name changed; the name, when the key has it, mixed in after: equal keys give equal hashes)
        BodyKey.Each(live.Count, i =>
        {
            var f = live[i];
            bool framed = f.FrameName != null && mayThrow.Contains(f);
            var c = LowCensus.Of(f.Body!);
            // (the key names each call's callee by whether it is a candidate (one of live): the memo holds while each callee still is
            // or is not, as when it was made; a family's member names its callees by their signatures only)
            bool fam = f.Family != null;
            if (c.ShareKey is not ShareMemo k || k.Table != symbols || k.Fn != f || k.Framed != framed || (object?)k.FrameName != f.FrameName
                || !fam && !SameCandidates(c.Calls, k.Candidates!, zero))
            {
                List<LowFunction>? cs = null;
                var (a0, b0) = Hash(f, zero, mayThrow, m.PosShown, true, symbols, g => (cs ??= []).Add(g));
                c.ShareKey = k = new ShareMemo(symbols, f, framed, f.FrameName, a0, b0, cs == null ? [] : [.. cs], fam ? null : Candidates(c.Calls, zero));
            }
            var (a, b) = (k.A, k.B);
            if (framed && !lend) Mix(ref a, ref b, symbols.Name(f.FrameName!));
            fixedHash[i] = (a, b);
            callees[i] = k.Callees;
        });
        int count = 1;
        for (int round = 0; round < 12; round++)
        {
            var keys = new Dictionary<(ulong, ulong), int>(live.Count);
            var next = new Dictionary<LowFunction, int>(live.Count);
            // (the hashes on every core, then numbered in order: lld's ICF rounds)
            var hashes = new (ulong, ulong)[live.Count];
            var prev = cls;
            BodyKey.Each(live.Count, i =>
            {
                var (a, b) = fixedHash[i];
                foreach (var g in callees[i]) Mix(ref a, ref b, prev[g]);
                hashes[i] = (a, b);
            });
            for (int i = 0; i < live.Count; i++)
            {
                var f = live[i];
                var k = hashes[i];
                if (!keys.TryGetValue(k, out int id)) keys[k] = id = keys.Count;
                next[f] = id;
            }
            cls = next;
            if (keys.Count == count) break;
            count = keys.Count;
        }
        var byCls = new Dictionary<int, List<LowFunction>>();
        foreach (var f in live) { if (!byCls.TryGetValue(cls[f], out var l)) byCls[cls[f]] = l = []; l.Add(f); }
        // (a group's members have the same key, not only the same hash of it: a member whose key differs from the
        // first's is left out)
        // (each class's keys compared on their own, on every core; the groups in the classes' order)
        // (each class's first key, then each other member's key against it, all on every core: a large class is not one thread's)
        var classes = byCls.Values.Where(l => l.Count >= 2).ToList();
        var firsts = new long[classes.Count][];
        BodyKey.Each(classes.Count, c => firsts[c] = Stream(classes[c][0], cls, mayThrow, m.PosShown, lend, symbols));
        var others = new List<(int c, int i)>();
        for (int c = 0; c < classes.Count; c++) for (int i = 1; i < classes[c].Count; i++) others.Add((c, i));
        var same = new bool[others.Count];
        BodyKey.Each(others.Count, k => { var (c, i) = others[k]; same[k] = StreamIs(classes[c][i], cls, mayThrow, m.PosShown, lend, symbols, firsts[c]); });
        var kept = new List<LowFunction>[classes.Count];
        for (int c = 0, k = 0; c < classes.Count; c++)
        {
            var l = new List<LowFunction> { classes[c][0] };
            for (int i = 1; i < classes[c].Count; i++, k++) if (same[k]) l.Add(classes[c][i]);
            kept[c] = l;
        }
        var groups = new List<List<LowFunction>>();
        foreach (var g in kept) if (g.Count > 1) groups.Add(g);
        return groups;
    }

    /// <summary>A member made a stub: one block, its constants and a call of a shared body, and the return.</summary>
    static bool IsStub(LowFunction f) => f.Body!.Blocks.Count == 1 && f.Body.Blocks[0].Code is var code && code.Count >= 2
        && code[^2] is { Op: Opc.Call, X: LowFunction { Name: var n } } && n.StartsWith("shared ", StringComparison.Ordinal) && code.Take(code.Count - 2).All(x => x.Op == Opc.Const);

    /// <summary>A body's share key's hash as made for a table of symbols and a frame flag, with no frame name (the key of the lending run),
    /// and the members it calls in the key's order: kept on the body's census (LowCensus.ShareKey) while its version is the same.</summary>
    sealed class ShareMemo(BodyKey.Symbols table, LowFunction fn, bool framed, string? frameName, ulong a, ulong b, LowFunction[] callees, bool[]? candidates)
    {
        /// <summary>Whether each of the body's calls (its census's, in order) was of a candidate when the key was made.</summary>
        public readonly bool[]? Candidates = candidates;
        public readonly BodyKey.Symbols Table = table;
        public readonly LowFunction Fn = fn;
        public readonly bool Framed = framed;
        public readonly string? FrameName = frameName;
        public readonly ulong A = a, B = b;
        public readonly LowFunction[] Callees = callees;
    }

    static bool[] Candidates(LowFunction[] calls, Dictionary<LowFunction, int> cls)
    {
        var r = new bool[calls.Length];
        for (int j = 0; j < calls.Length; j++) r[j] = cls.ContainsKey(calls[j]);
        return r;
    }

    static bool SameCandidates(LowFunction[] calls, bool[] was, Dictionary<LowFunction, int> cls)
    {
        if (calls.Length != was.Length) return false;
        for (int j = 0; j < calls.Length; j++) if (cls.ContainsKey(calls[j]) != was[j]) return false;
        return true;
    }

    static (ulong, ulong) Hash(LowFunction f, Dictionary<LowFunction, int> cls, HashSet<LowFunction> mayThrow, Func<int, bool>? posShown, bool lend, BodyKey.Symbols symbols, Action<LowFunction>? callee = null)
    {
        var o = new BodyKey.HashSink();
        Key(f, cls, mayThrow, posShown, lend, symbols, ref o, callee);
        return (o.A, o.B);
    }

    static void Mix(ref ulong a, ref ulong b, long v)
    {
        a = (a ^ (ulong)v) * 1099511628211UL;
        b = (b + (ulong)v) * 0xC2B2AE3D27D4EB4FUL; b ^= b >> 29;
    }

    static long[] Stream(LowFunction f, Dictionary<LowFunction, int> cls, HashSet<LowFunction> mayThrow, Func<int, bool>? posShown, bool lend, BodyKey.Symbols symbols)
    {
        var o = BodyKey.RentKeyList();
        Key(f, cls, mayThrow, posShown, lend, symbols, ref o);
        return BodyKey.KeyArray(o);
    }

    /// <summary>Whether a function's key is these numbers (compared as they come: BodyKey.CompareSink).</summary>
    static bool StreamIs(LowFunction f, Dictionary<LowFunction, int> cls, HashSet<LowFunction> mayThrow, Func<int, bool>? posShown, bool lend, BodyKey.Symbols symbols, long[] key)
    {
        var o = new BodyKey.CompareSink(key);
        Key(f, cls, mayThrow, posShown, lend, symbols, ref o);
        return o.Same;
    }

    /// <summary>A function's key: its graph as BodyKey writes it, but its i32 constants masked, each call naming its
    /// callee's group, and for a frame of a trace its name (unless the frames lend: then each member stays a frame, a
    /// stub calling the shared body) and the positions a trace shows. An instantiation of a generic definition may call
    /// another function of the same signature at a place (through the table, the callee's index a hidden parameter), and
    /// may read at offsets that differ (a thread static's place in the thread's block: the offset a hidden parameter
    /// added to the address).</summary>
    /// <summary>(callee: each call of a member writes its mark only and hands the member to callee, in the key's order.)</summary>
    static void Key<T>(LowFunction f, Dictionary<LowFunction, int> cls, HashSet<LowFunction> mayThrow, Func<int, bool>? posShown, bool lend, BodyKey.Symbols symbols, ref T o, Action<LowFunction>? callee = null) where T : struct, BodyKey.ISink
    {
        var body = f.Body!;
        o.Add(-1); foreach (var p in f.Sig.Params) o.Add((long)p);
        o.Add(-2); foreach (var r in f.Sig.Results) o.Add((long)r);
        o.Add(-3); foreach (var v in body.Vars) o.Add((long)v.Kind);
        bool framed = f.FrameName != null && mayThrow.Contains(f);
        if (framed) { o.Add(-4); if (!lend) o.Add(symbols.Name(f.FrameName!)); }
        if (f.Exports.Count > 0) { o.Add(-5); o.Add(f.Order); }
        bool fam = f.Family != null;
        if (fam) { o.Add(-6); o.Add(symbols.Name(f.Family!)); }
        var ri = BodyKey.RentRegionPlaces(body.Regions.Count);
        foreach (var r in body.Regions) ri[r] = ri.Count;
        // (the blocks numbered and the nodes placed in one walk, in Order's order: the arguments, then each block's phis and code)
        var bi = BodyKey.RentBlockPlaces(body.Blocks.Count);
        var ni = BodyKey.RentNodePlaces(body.ValueCount);
        foreach (var a in body.Args) ni.Place(a);
        foreach (var b in body.Blocks) { bi[b] = bi.Count; foreach (var n in b.Phis) ni.Place(n); foreach (var n in b.Code) ni.Place(n); }
        o.Add(-7);
        foreach (var r in body.Regions)
        {
            o.Add((long)r.Kind); o.Add(r.Parent.IsNull ? -1 : ri[r.Parent]); o.Add(r.Try.IsNull ? -1 : ri[r.Try]);
            o.Add(r.Tag == null ? -1 : symbols.Of(r.Tag)); o.Add(r.CatchRef ? 1 : 0);
            o.Add(r.Kind == RegionKind.Root ? -1 : bi.GetValueOrDefault(r.Entry, -2));
        }
        foreach (var b in body.Blocks)
        {
            o.Add(-8); o.Add(ri[b.Region]);
            foreach (var p in b.Preds) o.Add(bi[p]);
            o.Add(-9);
            foreach (var s in b.Succs) o.Add(bi[s]);
            foreach (var n in b.Phis) Node(ref o, n, cls, posShown, symbols, framed, fam, ni, callee);
            foreach (var n in b.Code) Node(ref o, n, cls, posShown, symbols, framed, fam, ni, callee);
        }

        static void Node(ref T o, FNode n, Dictionary<LowFunction, int> cls, Func<int, bool>? posShown, BodyKey.Symbols symbols, bool framed, bool fam, BodyKey.NodePlaces ni, Action<LowFunction>? callee)
        {
            o.Add(-10); o.Add((long)n.Op | (long)n.L << 8 | (long)n.Kind << 24 | (long)n.Sub << 32);
            foreach (var a in n.A) o.Add(ni.Get(a, -11));
            if (n.Scope != 0) { o.Add(-12); o.Add(n.Scope); }
            if (n.Probes != 0) { o.Add(-13); o.Add(n.Probes); }
            if (framed && n.Pos >= 0 && (posShown == null || posShown(n.Pos))) { o.Add(-14); o.Add(n.Pos); }
            if (n.Op == Opc.Const && n.Kind == VK.I32) return;
            if (fam && IsLoad(n)) return;
            o.Add(n.I); o.Add(BitConverter.DoubleToInt64Bits(n.D));
            switch (n.X)
            {
                case null: o.Add(0); break;
                case LowFunction g when n.Op == Opc.Call && fam:
                    o.Add(-15); foreach (var p in g.Sig.Params) o.Add((long)p); o.Add(-16); foreach (var r in g.Sig.Results) o.Add((long)r);
                    break;
                case LowFunction g when n.Op == Opc.Call:
                    if (cls.TryGetValue(g, out int c)) { o.Add(-17); if (callee != null) callee(g); else o.Add(c); } else { o.Add(-18); o.Add(symbols.Of(g)); }
                    break;
                default: o.Add(symbols.Of(n.X)); break;
            }
        }
    }

    // ------------------------------------------------------------------ plans

    /// <summary>A group and its differing values: per slot, each member's constant.</summary>
    sealed class Plan
    {
        public required List<LowFunction> Members;
        public required Dictionary<LowFunction, int> Index;
        public List<Val[]> Columns = [];                // [slot][member]
        public Dictionary<int, int> ConstSlot = [];     // a differing constant's place: its slot
        public Dictionary<int, int[]> CallSlots = [];   // a differing call's place: per callee slot, own slot, or -1 - constant
        public Dictionary<int, Val[]> CallConsts = [];  // a differing call's place: the callee slots whose value is the same for every member
        public Dictionary<int, int> OffsetSlot = [];    // a load whose offset differs: the slot of the offsets
        public Dictionary<int, int> IndirectSlot = [];  // a call whose callee differs (no shared group): the slot of the callees' table indices
        public LowFunction? Shared;
        public bool Dead;
        public bool Framed; // the members are frames of a trace
        public bool Lend;   // the members' frame names differ: each stays a frame (a stub that every call goes through)
        // (the slots' fixpoint: the plans whose columns and Dead a Slots of this plan can read (the plans of every function its
        // members call, itself among them); when it last ran (-1: never) and when its columns or Dead last changed; its columns'
        // key as that run left it)
        public Plan[] Reads = [];
        public int ComputedAt = -1, ChangedAt = -1;
        public string Key = "";
    }

    static int Max(Plan pl) => pl.Members[0].Family != null ? MaxFamilySlots : MaxSlots;

    /// <summary>Shares the groups. Returns the number of members made stubs.</summary>
    public static int Run(LowModule m, HashSet<LowFunction> mayThrow, bool lend)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var loopCalled = LoopCalled(m);
        if (!lend) s_order.Clear();
        // (the module's table, for both runs: a body's key kept from the first run is the key the second makes, ShareMemo)
        var symbols = Forwards.Symbols(m);
        var groups = Groups(m, mayThrow, lend, symbols);
        long tGroups = sw.ElapsedMilliseconds;
        var plans = new Dictionary<LowFunction, Plan>();
        foreach (var g in groups)
        {
            var pl = new Plan { Members = g, Index = g.Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i) };
            // (members in a trace's frames all have one; others never are on the stack when one is taken)
            pl.Framed = g[0].FrameName != null && mayThrow.Contains(g[0]);
            pl.Lend = pl.Framed && g.Any(x => x.FrameName != g[0].FrameName);
            foreach (var x in g) plans[x] = pl;
        }
        var all = plans.Values.Distinct().ToList();
        var calls = Graph.CallCounts(m);
        // (each plan's on every core: the bodies and the plans' map are only read here; a plan's reads are a set, read in no order)
        Il2Native.IL.Ir.Work.Each(all.Count, k =>
        {
            var pl = all[k];
            var reads = new HashSet<Plan> { pl };
            foreach (var x in pl.Members)
                foreach (var n in Order(x))
                    if (n.Op == Opc.Call && n.X is LowFunction g && plans.TryGetValue(g, out var cp)) reads.Add(cp);
            pl.Reads = [.. reads];
        }, per: 16);
        int clock = 0;
        // (a family's group that called a group given up calls it through the table instead: the slots again, until
        // no group is given up)
        for (int outer = 0; outer < 8; outer++)
        {
            // the slots, to a fixpoint: a differing call needs its callee group's values for each member's callee
            bool changed = true;
            for (int round = 0; changed && round < 30; round++)
            {
                changed = false;
                foreach (var pl in all)
                {
                    if (pl.Dead) continue;
                    // (a plan none of whose reads changed since its last run (nor its own columns in that run) would get the
                    // same columns again: not run. Slots is a function of the members' bodies, fixed here, and of the read
                    // plans' columns and Dead)
                    if (pl.ComputedAt >= 0 && pl.ChangedAt != pl.ComputedAt && Array.TrueForAll(pl.Reads, r => r == pl || r.ChangedAt <= pl.ComputedAt)) continue;
                    pl.ComputedAt = ++clock;
                    // (a change of the columns, not only of their number: a caller's call map is read off its callee's
                    // columns, and a callee whose columns changed order kept the count, so its callers passed their
                    // constants in the wrong places, c712)
                    int before = pl.Columns.Count;
                    string beforeKey = pl.Key;
                    if (!Slots(pl, plans, loopCalled, symbols)) { pl.Dead = true; pl.ChangedAt = clock; Died(pl, "slots"); changed = true; continue; }
                    pl.Key = ColumnsKey(pl.Columns, symbols);
                    if (pl.Columns.Count != before || pl.Key != beforeKey) { changed = true; pl.ChangedAt = clock; }
                }
            }
            bool died = false;
            foreach (var pl in all) if (!pl.Dead && (pl.Columns.Count > Max(pl) || !Pays(pl, calls))) { pl.Dead = true; pl.ChangedAt = ++clock; Died(pl, pl.Columns.Count > Max(pl) ? "max-slots " + pl.Columns.Count : "pays"); died = true; }
            if (!died) break;
        }
        // (a group that calls members of an unshared group at differing places is not shared either)
        for (bool again = true; again;)
        {
            again = false;
            foreach (var pl in all)
            {
                if (pl.Dead) continue;
                var order = Order(pl.Members[0]);
                foreach (var i in pl.CallSlots.Keys)
                    if (!plans.TryGetValue((LowFunction)order[i].X!, out var cp) || cp.Dead) { pl.Dead = true; Died(pl, "callee"); again = true; break; }
            }
        }
        long tSlots = sw.ElapsedMilliseconds;
        // (the callees called through the table: now in it)
        foreach (var pl in all)
        {
            if (pl.Dead) continue;
            foreach (var col in pl.Columns) Place(col);
            foreach (var cc in pl.CallConsts.Values) Place(cc);
        }
        void Place(Val[] col)
        {
            for (int j = 0; j < col.Length; j++)
                if (col[j].X is LowFunction t && col[j].I == -1) col[j] = col[j] with { I = m.TableSlot(t) };
        }
        foreach (var pl in all)
        {
            if (pl.Dead) continue;
            var r = pl.Members[0];
            pl.Shared = m.AddFunction("shared " + r.Name, new LowSig([.. r.Sig.Params, .. Enumerable.Repeat(VK.I32, pl.Columns.Count)], r.Sig.Results));
        }
        // the shared bodies
        foreach (var pl in all) if (!pl.Dead) SharedBody(pl, plans);
        // every other direct call of a member: its values and the shared body
        var stubsOf = new HashSet<LowFunction>(all.Where(p => !p.Dead).SelectMany(p => p.Members));
        var sharedNow = new HashSet<LowFunction>(all.Where(p => !p.Dead).Select(p => p.Shared!));
        // (each body alone, on every core: it reads the plans, settled above, and changes only itself)
        var callers = new List<LowFunction>(m.Functions.Count);
        foreach (var f in m.Functions)
            if (f.Body != null && f.ForwardTo == null && !f.Dead && !stubsOf.Contains(f) && !sharedNow.Contains(f)) callers.Add(f);
        var rewrote = new bool[callers.Count];
        BodyKey.Each(callers.Count, k =>
        {
            var f = callers[k];
            // (a body whose current scan names no member of a shared group has no call to rewrite: not walked)
            if (Graph.Current(f) is { } scan && !Array.Exists(scan.Calls, g => plans.TryGetValue(g, out var p) && !p.Dead && !p.Lend)) return;
            foreach (var b in f.Body!.Blocks)
                for (int i = 0; i < b.Code.Count; i++)
                {
                    var n = b.Code[i];
                    if (n.Op == Opc.Call && n.X is LowFunction g && plans.TryGetValue(g, out var pl) && !pl.Dead && !pl.Lend)
                    {
                        i += CallShared(f.Body, n, pl, pl.Columns.Select(col => col[pl.Index[g]]).ToList());
                        rewrote[k] = true;
                    }
                }
        });
        for (int k = 0; k < callers.Count; k++) if (rewrote[k]) { s_order.TryRemove(callers[k].Body!, out _); Graph.Touch(callers[k]); }
        // the members: stubs that pass their own values (their identity stays, for the table and the exports), no frame
        int stubs = 0;
        foreach (var pl in all)
        {
            if (pl.Dead) continue;
            foreach (var x in pl.Members)
            {
                Stub(x, pl.Shared!, pl.Columns.Select(col => col[pl.Index[x]]).ToList());
                if (!pl.Lend) x.FrameName = null;
                x.FrameSlots = null;
                stubs++;
            }
        }
        if (StatsOn) Console.Error.WriteLine($"share: groups {tGroups} ms, slots {tSlots - tGroups} ms, the rest {sw.ElapsedMilliseconds - tSlots} ms");
        if (lend) s_order.Clear();
        return stubs;
    }

    /// <summary>The call n of a member becomes a call of its group's shared body with the values given (constants put
    /// before it). Returns how many nodes went in before the call.</summary>
    static int CallShared(FBody body, FNode n, Plan pl, List<Val> values)
    {
        var b = n.Block;
        int at = b.Code.IndexOf(n);
        var extra = new FNode[values.Count];
        for (int k = 0; k < values.Count; k++)
        {
            extra[k] = body.Low(Opc.Const, VK.I32, i: values[k].I, x: values[k].X, block: b, id: body.NextId(), pos: n.Pos, scope: n.Scope);
            b.Code.Insert(at + k, extra[k]);
        }
        n.SetArgs([.. n.A, .. extra]);
        n.X = pl.Shared;
        return values.Count;
    }

    /// <summary>A member's body: a call of the shared body with its parameters and its own values.</summary>
    static void Stub(LowFunction f, LowFunction shared, List<Val> values)
    {
        var body = new FBody(f);
        body.Root = body.LowRegion(RegionKind.Root);
        body.Regions.Add(body.Root);
        var b = Graph.NewBlock(body, body.Root);
        for (int i = 0; i < f.Sig.Params.Length; i++) body.Args.Add(body.Low(Opc.Arg, f.Sig.Params[i], i: i, id: body.NextId(), block: b));
        var a = new List<FNode>(body.Args);
        foreach (var v in values)
        {
            var c = body.Low(Opc.Const, VK.I32, i: v.I, x: v.X, block: b, id: body.NextId());
            b.Code.Add(c);
            a.Add(c);
        }
        var call = body.Low(Opc.Call, shared.Sig.Result, x: shared, a: [.. a], block: b, id: body.NextId());
        b.Code.Add(call);
        b.Code.Add(body.Low(Opc.Ret, VK.Void, a: call.HasValue ? [call] : [], block: b, id: body.NextId()));
        f.Body = body;
        f.Builder = null;
    }

    /// <summary>The group's shared body: the first member's, its differing constants read from the last parameters, a
    /// load at differing offsets adding its slot to the address, a differing call of a shared group calling that group's
    /// shared body with the callee's values, one of no shared group calling through the table.</summary>
    static void SharedBody(Plan pl, Dictionary<LowFunction, Plan> plans)
    {
        var r = pl.Members[0];
        int np = r.Sig.Params.Length;
        var sh = pl.Shared!;
        sh.FrameName = pl.Framed && !pl.Lend ? r.FrameName : null; sh.LendsLines = pl.Lend; sh.ProgramCode = r.ProgramCode;
        // (the facts of the members' code that the back end's passes read: the frame's slots, when every member's frame
        // is laid out alike, and the statics no member's code can store; the stubs have no frame, and run what the
        // shared body runs)
        var members = pl.Members;
        if (members.All(x => x.FrameSlots != null && x.FrameSlots.SequenceEqual(r.FrameSlots!))) sh.FrameSlots = [.. r.FrameSlots!];
        sh.NoFramePromotion = members.Any(x => x.NoFramePromotion);
        if (members.All(x => x.StableStatics != null))
        {
            var stable = new Dictionary<object, object?>(r.StableStatics!);
            foreach (var x in members.Skip(1))
                foreach (var (k, v) in stable.ToList())
                    if (!x.StableStatics!.TryGetValue(k, out var xv) || !Equals(xv, v)) stable.Remove(k);
            sh.StableStatics = stable;
        }
        var body = Graph.CloneBody(r.Body!, sh, out var nodes, out _);
        sh.Body = body;
        var order = Order(r);
        FNode Slot(int s) => body.Args[np + s];
        var repl = new Dictionary<FNode, FNode>();
        FNode Before(FNode at, FNode n)
        {
            n.Block = at.Block; n.Id = body.NextId(); n.Pos = at.Pos; n.Scope = at.Scope;
            at.Block.Code.Insert(at.Block.Code.IndexOf(at), n);
            return n;
        }
        for (int i = 0; i < order.Count; i++)
        {
            var src = order[i];
            if (src.Op == Opc.Arg) continue;
            var n = nodes[src];
            if (pl.ConstSlot.TryGetValue(i, out int slot)) { repl[n] = Slot(slot); n.Block.Code.Remove(n); continue; }
            if (pl.OffsetSlot.TryGetValue(i, out int oslot))
            {
                var add = Before(n, body.Low(Opc.Lo, VK.I32, l: LOp.I32Add, a: [n.A[0], Slot(oslot)]));
                n.SetArgs([add, .. n.A.Skip(1)]);
                n.I = 0;
                continue;
            }
            if (pl.IndirectSlot.TryGetValue(i, out int islot))
            {
                n.Op = Opc.CallI;
                n.X = ((LowFunction)src.X!).Sig;
                n.SetArgs([.. n.A, Slot(islot)]);
                continue;
            }
            if (pl.CallSlots.TryGetValue(i, out var map))
            {
                var callee = plans[(LowFunction)src.X!];
                var extra = new FNode[map.Length];
                for (int c = 0; c < map.Length; c++)
                    extra[c] = map[c] >= 0 ? Slot(map[c]) : Before(n, body.Low(Opc.Const, VK.I32, i: pl.CallConsts[i][-1 - map[c]].I, x: pl.CallConsts[i][-1 - map[c]].X));
                n.SetArgs([.. n.A, .. extra]);
                n.X = callee.Shared;
                continue;
            }
            // (a call of one member of a shared group, the same for every member: its values, the shared body)
            if (n.Op == Opc.Call && n.X is LowFunction g && plans.TryGetValue(g, out var gp) && !gp.Dead && !gp.Lend)
                CallShared(body, n, gp, gp.Columns.Select(col => col[gp.Index[g]]).ToList());
        }
        Graph.ReplaceUses(body, repl);
    }

    static string ColumnsKey(List<Val[]> cols, BodyKey.Symbols symbols)
    {
        var sb = new StringBuilder();
        foreach (var col in cols)
        {
            foreach (var c in col) sb.Append(c.I).Append(':').Append(c.X == null ? 0 : symbols.Of(c.X)).Append('|');
            sb.Append(';');
        }
        return sb.ToString();
    }

    /// <summary>The group's slots: its differing constants, then for each differing call the callee group's slots in
    /// the callee member each member calls (one slot per distinct column of values). False: not shareable.</summary>
    static bool Slots(Plan pl, Dictionary<LowFunction, Plan> plans, HashSet<LowFunction> loopCalled, BodyKey.Symbols symbols)
    {
        var g = pl.Members; var r = g[0];
        var orders = g.Select(Order).ToList();
        var ro = orders[0];
        var cols = new List<Val[]>(); var keyOf = new Dictionary<string, int>();
        int SlotOf(Val[] col)
        {
            var key = ColumnsKey([col], symbols);
            if (!keyOf.TryGetValue(key, out int s)) { keyOf[key] = s = cols.Count; cols.Add(col); }
            return s;
        }
        var constSlot = new Dictionary<int, int>(); var callSlots = new Dictionary<int, int[]>(); var callConsts = new Dictionary<int, Val[]>(); var indirect = new Dictionary<int, int>(); var offsetSlot = new Dictionary<int, int>();
        for (int i = 0; i < ro.Count; i++)
        {
            var ri = ro[i];
            if (ri.Op == Opc.Const && ri.Kind == VK.I32)
            {
                // (the members' constants looked at in place first: most places are the same in every member)
                var v0 = new Val(ri.I, ri.X);
                int d = 1;
                while (d < orders.Count && new Val(orders[d][i].I, orders[d][i].X).Same(v0)) d++;
                if (d == orders.Count) continue;
                var col = new Val[orders.Count];
                for (int x = 0; x < col.Length; x++) col[x] = new Val(orders[x][i].I, orders[x][i].X);
                constSlot[i] = SlotOf(col);
            }
            else if (IsLoad(ri))
            {
                int d = 1;
                while (d < orders.Count && orders[d][i].I == ri.I) d++;
                if (d == orders.Count) continue;
                if (r.Family == null || orders.Any(o => o[i].I < 0)) return false;
                offsetSlot[i] = SlotOf([.. orders.Select(o => new Val(o[i].I, null))]);
            }
            else if (ri.Op == Opc.Call && ri.X is LowFunction)
            {
                int d = 1;
                while (d < orders.Count && orders[d][i].X == ri.X) d++;
                if (d == orders.Count) continue;
                var targets = new LowFunction[orders.Count];
                for (int x = 0; x < targets.Length; x++) targets[x] = (LowFunction)orders[x][i].X!;
                // (a frame that lends is called through its stub, which differs here; the group calling itself: each
                // member itself, its slots passed on as they are)
                if (!plans.TryGetValue(targets[0], out var cp) || cp.Dead || targets.Any(t => !plans.TryGetValue(t, out var tp) || tp != cp)
                    || cp.Lend || cp == pl && Enumerable.Range(0, g.Count).Any(x => targets[x] != g[x]))
                {
                    // (a family's members calling functions that are not one shared group, of one signature: through
                    // the table, each member's callee's index a slot)
                    if (r.Family == null || targets.Any(t => !t.Sig.Equals(targets[0].Sig))) return false;
                    if (Inliner.Size(r.Body!) < IndirectMin && g.Any(loopCalled.Contains))
                    {
                        if (StatsOn) Console.Error.WriteLine($"share: short, not through the table: {g.Count} of {Inliner.Size(r.Body!)} nodes, {string.Join(" | ", g.Select(x => x.Name))} calling {targets[0].Name}");
                        return false;
                    }
                    indirect[i] = SlotOf([.. targets.Select(t => new Val(-1, t))]);
                    continue;
                }
                var map = new int[cp.Columns.Count];
                var consts = new List<Val>();
                for (int c = 0; c < cp.Columns.Count; c++)
                {
                    var col = targets.Select(t => cp.Columns[c][cp.Index[t]]).ToArray();
                    if (col.All(x => x.Same(col[0]))) { map[c] = -1 - consts.Count; consts.Add(col[0]); }
                    else map[c] = SlotOf(col);
                }
                callSlots[i] = map; callConsts[i] = [.. consts];
            }
        }
        pl.Columns = cols; pl.ConstSlot = constSlot; pl.CallSlots = callSlots; pl.CallConsts = callConsts; pl.IndirectSlot = indirect; pl.OffsetSlot = offsetSlot;
        return true;
    }

    /// <summary>The functions called directly from inside a loop of some function.</summary>
    static HashSet<LowFunction> LoopCalled(LowModule m)
    {
        var r = new HashSet<LowFunction>();
        foreach (var l in Graph.LoopCalls(m.Functions)) if (l != null) r.UnionWith(l);
        return r;
    }

    /// <summary>Whether sharing saves more than it costs: the bodies but one, against a stub per member and the values
    /// pushed at the calls.</summary>
    static bool Pays(Plan pl, Dictionary<LowFunction, int> calls)
    {
        int n = pl.Members.Count, body = Inliner.Size(pl.Members[0].Body!), k = pl.Columns.Count;
        // (a stub stays only for a member the table or an export holds: the others' calls all go to the shared body)
        int kept = pl.Lend ? n : pl.Members.Count(x => x.InTable || x.TableRoot || x.Exports.Count > 0);
        long sites = pl.Lend ? 0 : pl.Members.Sum(x => (long)calls.GetValueOrDefault(x));
        long cost = kept * (long)(pl.Members[0].Sig.Params.Length + k + 2) + sites * k + body / 4;
        return (long)(n - 1) * body > cost;
    }

    // ------------------------------------------------------------------ measurement

    static readonly Dictionary<LowFunction, string> s_died = [];
    static void Died(Plan pl, string why) { if (WhyOn) foreach (var x in pl.Members) s_died[x] = why; }

    /// <summary>The measurement (IL2NATIVE_SHARE_STATS=1): per group, the constants that differ and the calls whose
    /// callee differs.</summary>
    public static void Stats(LowModule m, HashSet<LowFunction> mayThrow, bool lend)
    {
        s_order.Clear();
        var groups = Groups(m, mayThrow, lend, new BodyKey.Symbols());
        var calls = Graph.CallCounts(m);
        long saved = 0, members = 0, siteCost = 0;
        var kHist = new SortedDictionary<int, (int groups, long nodes)>();
        foreach (var g in groups)
        {
            var orders = g.Select(Order).ToList();
            var ro = orders[0];
            int kConst = 0, kCall = 0;
            for (int i = 0; i < ro.Count; i++)
            {
                var ri = ro[i];
                if (ri.Op == Opc.Const && ri.Kind == VK.I32) { if (orders.Any(o => !new Val(o[i].I, o[i].X).Same(new Val(ri.I, ri.X)))) kConst++; }
                else if (ri.Op == Opc.Call && orders.Any(o => o[i].X != ri.X)) kCall++;
            }
            int k = kConst + kCall;
            long body = Inliner.Size(g[0].Body!);
            saved += (g.Count - 1) * body;
            members += g.Count;
            siteCost += g.Sum(x => (long)calls.GetValueOrDefault(x)) * k;
            var h = kHist.GetValueOrDefault(Math.Min(k, 9));
            kHist[Math.Min(k, 9)] = (h.groups + 1, h.nodes + (g.Count - 1) * body);
        }
        long total = m.Functions.Where(f => f.Body != null && f.ForwardTo == null).Sum(f => (long)Inliner.Size(f.Body!));
        Console.Error.WriteLine($"share: {groups.Count} groups of {members} functions; {saved} of {total} nodes would go ({100.0 * saved / Math.Max(1, total):F1}%), call sites would push {siteCost} constants");
        foreach (var (k, (n, nodes)) in kHist) Console.Error.WriteLine($"  {(k == 9 ? "9+" : k.ToString()),3} differing: {n,6} groups, {nodes,9} nodes");
    }

    /// <summary>IL2NATIVE_SHARE_WHY=1 (after sharing): families of functions (names with their type arguments taken out,
    /// one signature) that still have several bodies, and for a pair of them the first node that differs.</summary>
    public static void Why(LowModule m)
    {
        s_order.Clear();
        static string Strip(string n)
        {
            var sb = new StringBuilder(); int d = 0;
            foreach (var c in n.Split('(')[0]) { if (c == '<') { if (d++ == 0) sb.Append("<>"); } else if (c == '>') d--; else if (d == 0) sb.Append(c); }
            return sb.ToString();
        }
        var fam = new Dictionary<string, List<LowFunction>>();
        foreach (var f in m.Functions)
        {
            if (f.Body == null || f.ForwardTo != null || !f.RefFamily || f.Name.StartsWith("shared ", StringComparison.Ordinal)) continue;
            // (a stub: a call of a shared body)
            if (IsStub(f)) continue;
            var k = Strip(f.Name) + " | " + f.Sig;
            if (!fam.TryGetValue(k, out var l)) fam[k] = l = [];
            l.Add(f);
        }
        var reasons = new Dictionary<string, (int n, long nodes, string ex)>();
        foreach (var (k, l) in fam)
        {
            if (l.Count < 2) continue;
            long extra = l.Sum(f => (long)Inliner.Size(f.Body!)) - l.Max(f => Inliner.Size(f.Body!));
            var a = l[0]; var oa = Order(a);
            var b = l.FirstOrDefault(x => x != a && Order(x).Count == oa.Count) ?? l[1]; var ob = Order(b);
            string why;
            if (oa.Count != ob.Count) why = "length";
            else if (!a.Body!.Vars.Select(v => v.Kind).SequenceEqual(b.Body!.Vars.Select(v => v.Kind))) why = "variables";
            else
            {
                why = "same?";
                for (int i = 0; i < oa.Count; i++)
                {
                    var x = oa[i]; var y = ob[i];
                    if (x.Op != y.Op || x.L != y.L) { why = "op " + (x.Op == Opc.Lo ? x.L.ToString() : x.Op.ToString()) + "/" + (y.Op == Opc.Lo ? y.L.ToString() : y.Op.ToString()); break; }
                    if (x.Op == Opc.Const && x.Kind == VK.I32) continue;
                    if (x.I != y.I) { why = "imm " + x.Op; break; }
                    if (!(x.Op == Opc.Call && x.X is LowFunction cx && y.X is LowFunction cy && cx.Sig.Equals(cy.Sig))
                        && !LowCompare.SameSymbol(x.X, y.X))
                    {
                        why = x.X is LowFunction g && y.X is LowFunction h ? "call " + Strip(g.Name).Split(' ')[0] + " / " + Strip(h.Name).Split(' ')[0] : "ref " + x.Op; break;
                    }
                    if (x.Scope != y.Scope) { why = "inl"; break; }
                    if (x.Pos != y.Pos) { why = "pos"; break; }
                }
                if (why == "same?" && a.FrameName != b.FrameName) why = "frame";
                if (why == "same?") why = "same: " + (s_died.TryGetValue(a, out var dw) ? dw : "not grouped");
            }
            var cat = why.StartsWith("call ") ? "call" : why.StartsWith("op") ? "op" : why;
            var e = reasons.GetValueOrDefault(cat);
            reasons[cat] = (e.n + 1, e.nodes + extra, e.ex ?? (k + "  [" + why + "]  " + a.Name + "  ~  " + b.Name));
            var e2 = reasons.GetValueOrDefault("  " + why);
            reasons["  " + why] = (e2.n + 1, e2.nodes + extra, e2.ex ?? (a.Name + "  ~  " + b.Name));
        }
        foreach (var (r, (n, nodes, ex)) in reasons.Where(kv => !kv.Key.StartsWith("  ")).OrderByDescending(kv => kv.Value.nodes))
            Console.Error.WriteLine($"why: {r,-10} {n,6} families {nodes,9} nodes   e.g. {ex}");
        foreach (var (r, (n, nodes, ex)) in reasons.Where(kv => kv.Key.StartsWith("  ")).OrderByDescending(kv => kv.Value.nodes).Take(40))
            Console.Error.WriteLine($"why: {r,-60} {n,6} {nodes,9}   e.g. {ex}");
        s_died.Clear();
        s_order.Clear();
    }
}
