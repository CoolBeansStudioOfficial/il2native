#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>The type solve in rounds on every core (ME-R4.16). Each round evaluates every queued method on the pool against the state
/// as the round found it (phase A), and keeps what the evaluation would change in the shared state (the writes, the escapes, the readers
/// it registers, the variables it read that are none yet) in its <see cref="Effects"/>. Then on the compile thread, in the methods' order
/// (phase B): first every method's reads are registered (its pending variables made, in the order it asked them), then every method's
/// changes are applied; a change notifies the readers of what grew, which are the next round's methods, sorted by the methods' order.
/// <para>Why the result is the one the one-at-a-time worklist reached: the solve is a least fixed point of a system of monotone
/// functions over a finite lattice. A variable's value is a set of type ids with a cap (past <see cref="Cap"/> members it is Top,
/// null), ordered by inclusion with Top above all: Join is the least upper bound there (a union past the cap is Top whatever order the
/// union was made in: the cap is on the union, which only grows). Every value a node computes (Value) is monotone in the variables and
/// values it reads: Filter keeps a set's members its static type admits (Top: the cone, which holds every admitted member), the reads
/// join, the targets of a call grow with the receiver's set; the alias relation only grows (a key escapes, never comes back; a slot-like
/// key is added, never removed); LeafTop is a bit beside Top that a non-leaf write takes away and nothing gives back, so it ends as
/// "every write was a leaf", whatever their order. A round's evaluation reads values that are below the fixed point (they came from
/// the roots by these functions), so what it writes is too; every variable a method read is registered before any write of the round
/// is applied, so a write that changes it brings the method back in the next round. The rounds stop when no write changes anything: then
/// every function holds at the values, a fixed point, and being reached from below by monotone steps, the least one. The worklist
/// before it was one schedule of the same chaotic iteration; this is another. The one rule that was not order-free is made so in
/// VarId: a slot-like key made with something in it notifies the keys it aliases, as a write would.</para>
/// <para>Determinism: a phase-A evaluation reads only the round's state and its own method's; the memos it fills are pure functions of
/// what they read and go into its worker's own layer (JobLayer); its sets into its worker's pool (equal by content). Anything that would
/// make a shared id there (a key, a pseudo-type, a local key's type, an address site, a solve variable written in place) throws
/// <see cref="SerialOnly"/>: that method is evaluated again, whole, on the compile thread at its place in phase B. So the variables'
/// ids, the keys' and the pseudo-types' follow the round's order, the same at every worker count and run.</para></summary>
public sealed partial class ProgramSolution
{
    /// <summary>A round's evaluation reached something that must be made on the compile thread: it is made again there.</summary>
    internal sealed class SerialOnly : Exception
    {
        public SerialOnly() : base("a type-set evaluation that runs on the compile thread") { }
    }

    /// <summary>One method's evaluation in a round: what it changes, kept for phase B.</summary>
    sealed class Effects
    {
        /// <summary>The variables read that are none yet, in the order asked (handle -1 - index), and their sets (InitOf).</summary>
        public readonly List<Var> PendVars = [];
        public readonly List<IdSet?> PendInit = [];
        public readonly Dictionary<Var, int> PendIx = new();
        /// <summary>The variables read (handles): the method is their reader; and those read as keys (ReadKeys).</summary>
        public readonly List<int> Regs = [];
        public readonly List<int> ReadKeys = [];
        public readonly HashSet<int> RegSeen = [], KeySeen = [];
        public readonly List<FxOp> Ops = [];
        public bool Failed;
        public void Clear() { PendVars.Clear(); PendInit.Clear(); PendIx.Clear(); Regs.Clear(); ReadKeys.Clear(); RegSeen.Clear(); KeySeen.Clear(); Ops.Clear(); }
    }

    enum FxKind : byte { Write, WriteAddr, Escape, WrittenThrough, SolvedThrough }

    /// <summary>A change kept: Write (V, Set, Flag: LeafOk as the evaluation saw it), WriteAddr (V, Set), Escape (Set: keys),
    /// WrittenThrough (V, Flag: placed), SolvedThrough (Set: keys, Node: the address node).</summary>
    readonly record struct FxOp(FxKind Kind, Var V, IdSet? Set, bool Flag, int Node);

    /// <summary>The slot-like keys made with something in them while phase B registers the reads: notified after (VarId).</summary>
    List<int>? _freshDefer;
    /// <summary>The solve's enqueue while it runs (VarId's notification).</summary>
    Action<MethodDesc>? _enqueueNow;
    internal (int Rounds, int Fallbacks, long Prepare, long A, long B) TypeSetsRounds;

    /// <summary>A variable's handle in a round's evaluation: its id, or a pending one (-1 - index) when it is none yet.</summary>
    int Handle(State st, Effects fx, Var v)
    {
        if (st.Ids.TryGetValue(v, out int id)) return id;
        if (!fx.PendIx.TryGetValue(v, out int i))
        {
            i = fx.PendVars.Count;
            fx.PendVars.Add(v);
            fx.PendInit.Add(InitOf(st, v));
            fx.PendIx[v] = i;
        }
        return -1 - i;
    }

    /// <summary>The method being evaluated reads the variable: kept once, unless it is its reader already.</summary>
    static void Reg(State st, Effects fx, int h)
    {
        if (h >= 0 && st.Readers[h].Contains(_curState!)) return;
        if (fx.RegSeen.Add(h)) fx.Regs.Add(h);
    }

    /// <summary>The variable is read as a key (ReadKeys): kept once, unless it is one already.</summary>
    static void RegKey(State st, Effects fx, int h)
    {
        if (h >= 0 && st.ReadKeys.Contains(h)) return;
        if (fx.KeySeen.Add(h)) fx.ReadKeys.Add(h);
    }

    /// <summary>The alias lists a key's escape made again (phase B), brought up to date after it.</summary>
    List<int>? _aliasesReset;

    /// <summary>The set of a handle: the variable's, or InitOf's for a pending one (what VarId will give it).</summary>
    static IdSet? SetOfH(State st, Effects fx, int h) => h >= 0 ? st.Sets[h] : fx.PendInit[-1 - h];

    /// <summary>AliasesOf without writing: the list as phase B left it, or one made here (a key read for the first time; a pending one
    /// never escaped, FrozenMayAlias).</summary>
    List<int> AliasesA(State st, int h, MemKey k)
    {
        if (h >= 0 && _aliasesOf.TryGetValue(h, out var r) && r.Seen == st.SlotLike.Count) return r.Ids;
        var l = new List<int>();
        foreach (int sk in st.SlotLike)
        {
            if (sk == h) continue;
            if (h >= 0 ? KeysMayAlias(st, h, sk) : FrozenMayAlias(st, k, sk)) l.Add(sk);
        }
        return l;
    }

    readonly Dictionary<string, int> _fallbackWhy = new();
    static readonly Action<MethodDesc> s_noEnqueue = _ => throw new SerialOnly();

    /// <summary>The rounds (see the file's header). Returns the evaluations made.</summary>
    int SolveRounds(State st, Dictionary<MethodDesc, FBody> bodies)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var layers = new Dictionary<object, object>?[Math.Max(1, Work.PoolSize)];
        WorkerPools(true);
        try
        {
            PrepareRounds(st, bodies, layers);
            long tPrep = System.Diagnostics.Stopwatch.GetTimestamp();
            var order = new Dictionary<MethodDesc, int>();
            var cur = new List<MethodDesc>();
            foreach (var m in Methods.Items) if (bodies.ContainsKey(m) && !order.ContainsKey(m)) { order[m] = order.Count; cur.Add(m); }
            var next = new List<MethodDesc>();
            var inNext = new HashSet<MethodDesc>();
            void EnqueueNext(MethodDesc m) { if (order.ContainsKey(m) && inNext.Add(m)) next.Add(m); }
            _enqueueNow = EnqueueNext;
            int evaluations = 0, rounds = 0, fallbacks = 0;
            long ta = 0, tb = 0, tReg = 0, tApply = 0, tFall = 0;
            int slotLikeSeen = -1, readKeysSeen = 0;
            _aliasesReset = [];
            while (cur.Count > 0)
            {
                rounds++;
                evaluations += cur.Count;
                var list = cur;
                var fxs = new Effects[list.Count];
                long a0 = System.Diagnostics.Stopwatch.GetTimestamp();
                Work.Each(list.Count, k => { var fx = fxs[k] = new Effects(); EvaluateInRound(list[k], bodies[list[k]], st, fx, layers); }, per: 8);
                long b0 = System.Diagnostics.Stopwatch.GetTimestamp();
                ta += b0 - a0;
                // (phase B, first: every read registered, before any change of the round is applied)
                _freshDefer = [];
                for (int k = 0; k < list.Count; k++) if (!fxs[k].Failed) Register(st, fxs[k], _methodStates[list[k]]);
                var fresh = _freshDefer;
                _freshDefer = null;
                foreach (int id in fresh) Changed(st, st.Vars[id], id, EnqueueNext);
                long b1 = System.Diagnostics.Stopwatch.GetTimestamp(); tReg += b1 - b0;
                // (then the changes, in the methods' order; a failed evaluation made again here, whole)
                for (int k = 0; k < list.Count; k++)
                {
                    if (fxs[k].Failed) { long f0 = System.Diagnostics.Stopwatch.GetTimestamp(); fallbacks++; Evaluate(list[k], bodies[list[k]], st, EnqueueNext); tFall += System.Diagnostics.Stopwatch.GetTimestamp() - f0; }
                    else Apply(st, list[k], fxs[k], EnqueueNext);
                }
                long b2 = System.Diagnostics.Stopwatch.GetTimestamp(); tApply += b2 - b1;
                // (every read key's alias list brought up to date: the next round reads them without writing. All of them when a slot-like
                // key was added; else the keys read for the first time and those an escape made again)
                // (each list is its key's own, extended by KeysMayAlias, a pure function of the two keys and the escapes: on every core)
                int from = st.SlotLike.Count != slotLikeSeen ? 0 : readKeysSeen;
                var stale = new List<AliasList>();
                var staleSeen = new HashSet<AliasList>(ReferenceEqualityComparer.Instance);
                void Stale(int id)
                {
                    if (!_aliasesOf.TryGetValue(id, out var al)) _aliasesOf[id] = al = new AliasList { Key = id };
                    if (al.Seen < st.SlotLike.Count && staleSeen.Add(al)) stale.Add(al);
                }
                for (int i = from; i < st.ReadKeyList.Count; i++) Stale(st.ReadKeyList[i]);
                foreach (int id in _aliasesReset!) Stale(id);
                _aliasesReset.Clear();
                Work.Each(stale.Count, k =>
                {
                    int w = Work.WorkerIndex;
                    var was = JobLayer.Use(w >= 0 && w < layers.Length ? layers[w] ??= JobLayer.NewLayer() : JobLayer.NewLayer());
                    try
                    {
                        var al = stale[k];
                        for (; al.Seen < st.SlotLike.Count; al.Seen++)
                        {
                            int sk = st.SlotLike[al.Seen];
                            if (sk != al.Key && KeysMayAlias(st, al.Key, sk)) al.Ids.Add(sk);
                        }
                    }
                    finally { JobLayer.Use(was); }
                }, per: 64);
                slotLikeSeen = st.SlotLike.Count; readKeysSeen = st.ReadKeyList.Count;
                tb += System.Diagnostics.Stopwatch.GetTimestamp() - b0;
                next.Sort((x, y) => order[x].CompareTo(order[y]));
                cur = next;
                next = new List<MethodDesc>();
                inNext.Clear();
            }
            TypeSetsRounds = (rounds, fallbacks, tPrep - t0, ta, tb);
            if (s_typeSetsTrace)
            {
                static long Ms(long t) => t * 1000 / System.Diagnostics.Stopwatch.Frequency;
                Console.Error.WriteLine($"typesets: phase B: register {Ms(tReg)} ms, apply {Ms(tApply - tFall)} ms, again on the compile thread {Ms(tFall)} ms, alias lists {Ms(tb - tReg - tApply)} ms");
                foreach (var (why, c) in _fallbackWhy.OrderByDescending(x => x.Value).Take(12)) Console.Error.WriteLine($"typesets:   again {c}: {why}");
            }
            return evaluations;
        }
        finally
        {
            _enqueueNow = null; _freshDefer = null; _aliasesReset = null;
            WorkerPools(false);
        }
    }

    /// <summary>Phase A: one method's evaluation on a worker, its changes kept in fx; on SerialOnly (or any failure) none kept, and the
    /// method marked to be evaluated whole on the compile thread.</summary>
    void EvaluateInRound(MethodDesc m, FBody body, State st, Effects fx, Dictionary<object, object>?[] layers)
    {
        int w = Work.WorkerIndex;
        var was = JobLayer.Use(w >= 0 && w < layers.Length ? layers[w] ??= JobLayer.NewLayer() : JobLayer.NewLayer());
        Scr.Fx = fx;
        try { Evaluate(m, body, st, s_noEnqueue); }
        catch (Exception e)
        {
            if (s_typeSetsTrace) lock (_fallbackWhy) { string why = e is SerialOnly ? (e.StackTrace ?? "").Split((char)10).Skip(1).FirstOrDefault()?.Trim() ?? "" : e.GetType().Name + ": " + e.Message; _fallbackWhy[why] = _fallbackWhy.GetValueOrDefault(why) + 1; }
            fx.Clear();
            fx.Failed = true;
            t_scratch = null; // (its flags and lists as the failure left them)
            var ms = _methodStates[m];
            ms.Full = true;
            List<int>? pend = null;
            foreach (int key in ms.Reads.Keys) if (key < 0) (pend ??= []).Add(key);
            if (pend != null) foreach (int key in pend) ms.Reads.Remove(key);
        }
        finally
        {
            if (t_scratch is { } s) { s.Fx = null; s.CurState = null; s.CurMethod = null; s.CurNode = default; }
            JobLayer.Use(was);
        }
    }

    /// <summary>Phase B's first part for one method: its pending variables made (in the order it asked), it registered as the reader of
    /// what it read, the read keys noted, its nodes' reads of pending variables moved to their ids.</summary>
    void Register(State st, Effects fx, MethodState ms)
    {
        int[]? map = null;
        if (fx.PendVars.Count > 0)
        {
            map = new int[fx.PendVars.Count];
            for (int i = 0; i < map.Length; i++) map[i] = VarId(st, fx.PendVars[i]);
        }
        foreach (int h in fx.Regs) st.Readers[h >= 0 ? h : map![-1 - h]].Add(ms);
        foreach (int h in fx.ReadKeys) { int id = h >= 0 ? h : map![-1 - h]; if (st.ReadKeys.Add(id)) st.ReadKeyList.Add(id); }
        if (map != null)
            for (int i = 0; i < map.Length; i++)
                if (ms.Reads.Remove(-1 - i, out var nodes))
                {
                    if (!ms.Reads.TryGetValue(map[i], out var l)) ms.Reads[map[i]] = nodes;
                    else l.AddRange(nodes);
                }
    }

    /// <summary>Phase B's second part for one method: its changes, in the order it made them.</summary>
    void Apply(State st, MethodDesc m, Effects fx, Action<MethodDesc> enqueue)
    {
        foreach (var op in fx.Ops)
            switch (op.Kind)
            {
                case FxKind.Write: WriteCore(st, op.V, op.Set, enqueue, default, op.Flag); break;
                case FxKind.WriteAddr: WriteAddr(st, op.V, op.Set, enqueue); break;
                case FxKind.Escape: EscapeKeys(st, op.Set, enqueue); break;
                case FxKind.WrittenThrough: AddWrittenThrough(st, VarId(st, op.V), op.Flag); break;
                case FxKind.SolvedThrough: st.SolvedThrough[(m, op.Node)] = op.Set!.Value; break;
            }
    }

    /// <summary>What the rounds' evaluations read that is made on first ask, made before them: the solve's lazy tables, every method's
    /// pass-through parameters and parameter stores (on every core, kept in the methods' order), and the keys the bodies name
    /// (addresses of fields and elements, frame variables whose address is taken, array data references), interned in the methods' order,
    /// body order.</summary>
    void PrepareRounds(State st, Dictionary<MethodDesc, FBody> bodies, Dictionary<object, object>?[] layers)
    {
        _ = FrameKey; _ = LocalKey;
        LeafBoxes();
        _allIndex ??= BuildAllIndex();
        _ = DelegateOnly(); _ = ThunkArgumentBoxes(); _ = ReflectionValueParam; _ = ThunksNamedInIr(); _ = HolderCounts();
        _ = StoreIdx; _ = ReflectScope(); _ = ReflectionSetsFields;
        _anyUnsafeAs ??= Methods.Items.Any(m => Summary(m) is { } su && su.Aliased.Count > 0);
        if (_anyUnsafeAs == true) RelMasks(null, Reinterpretations(), _host.DispatchDefs);
        foreach (var (bm, bs) in _prebuilt) _methodStates[bm] = bs;
        _prebuilt.Clear();
        var items = Methods.Items.ToArray();
        var pt = new int[]?[items.Length];
        var ps = new (FieldDesc F, int P)[]?[items.Length];
        var keys = new List<(MemKey K, TypeDesc? T, bool Local)>?[items.Length];
        Work.Each(items.Length, k =>
        {
            int w = Work.WorkerIndex;
            var was = JobLayer.Use(w >= 0 && w < layers.Length ? layers[w] ??= JobLayer.NewLayer() : JobLayer.NewLayer());
            try
            {
                var m = items[k];
                if (Covers(m))
                {
                    if (!_passThrough.ContainsKey(m)) pt[k] = PassThrough0(m);
                    if (!_paramStores.ContainsKey(m)) ps[k] = ParamStores0(m);
                }
                if (bodies.TryGetValue(m, out var b)) keys[k] = KeysNamed(m, b);
            }
            finally { JobLayer.Use(was); }
        }, per: 16);
        for (int k = 0; k < items.Length; k++)
        {
            var m = items[k];
            if (Covers(m))
            {
                if (!_passThrough.ContainsKey(m)) _passThrough[m] = pt[k];
                if (!_paramStores.ContainsKey(m)) _paramStores[m] = ps[k]!;
            }
            if (keys[k] is { } l)
                foreach (var (key, t, local) in l)
                {
                    int id = Keys.Intern(key);
                    if (local && !_localTypes.Has(id)) _localTypes.Put(id, t);
                }
        }
    }

    /// <summary>The keys a method's evaluation names by its nodes alone (AddrOf's, Value's and Sinks' asks), with a frame variable's type.</summary>
    List<(MemKey K, TypeDesc? T, bool Local)> KeysNamed(MethodDesc m, FBody body)
    {
        var l = new List<(MemKey, TypeDesc?, bool)>();
        HashSet<int>? taken = null;
        foreach (var bl in body.Blocks) foreach (var n in bl.Code) if (n.Op == Opc.LocA) (taken ??= []).Add((int)n.I);
        void Node(FNode n)
        {
            if (AddressKeyOf(n) is { } ak) { l.Add((ak, null, false)); return; }
            switch (n.Op)
            {
                case Opc.LocA when !s_noLocalKeys:
                    if (!_tokMode && n.Type is ByRefType { ParameterType: var lt } && InlineElementField(lt) is { } ef) l.Add((FKey(ef), null, false));
                    else l.Add((new MemKey(KeyKind.Var, m, (int)n.I), (n.Type as ByRefType)?.ParameterType, true));
                    break;
                case Opc.VarLd or Opc.VarSt when !s_noLocalKeys && taken != null && taken.Contains((int)n.I):
                    l.Add((new MemKey(KeyKind.Var, m, (int)n.I), body.Var((int)n.I).Type, true));
                    break;
                case Opc.Call when n.X is MethodDesc cm && IsArrayDataReference(cm) is { } et:
                    l.Add((MemKey.Elem(et), null, false));
                    break;
            }
        }
        foreach (var bl in body.Blocks)
        {
            foreach (var n in bl.Phis) Node(n);
            foreach (var n in bl.Code) Node(n);
        }
        return l;
    }
}
